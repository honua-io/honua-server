// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Tests.Features.Admin;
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
    public async Task QueryDensity_NonNumericWeightField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryDensity", new
        {
            mode = "hex",
            cellSize = 50000,
            weightField = "name",
            f = "json"
        });

        body.Should().Contain("weightField").And.Contain("numeric");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_UnknownWeightField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryDensity", new
        {
            mode = "hex",
            cellSize = 50000,
            weightField = "nonexistent_weight",
            f = "json"
        });

        body.Should().Contain("nonexistent_weight").And.Contain("weightField");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_UnknownGroupByField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            groupByFields = "nonexistent_group",
            f = "json"
        });

        body.Should().Contain("nonexistent_group").And.Contain("groupByFields");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_UnknownOutStatisticField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"nonexistent_stat\",\"outStatisticFieldName\":\"stat_count\"}]",
            f = "json"
        });

        body.Should().Contain("nonexistent_stat").And.Contain("outStatistics");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_NumericStatisticOnTextField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            outStatistics = "[{\"statisticType\":\"sum\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"sum_name\"}]",
            f = "json"
        });

        body.Should().Contain("name").And.Contain("numeric");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_CountStatisticOnTextField_ReturnsOk()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"name_count\"}]",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTheory]
    [InlineData("bufferGeometry")]
    [InlineData("geometry")]
    [InlineData("featureCount")]
    [InlineData("_inputCount")]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_ReservedOutStatisticAlias_ReturnsBadRequest(string alias)
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            outStatistics = $"[{{\"statisticType\":\"count\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"{alias}\"}}]",
            f = "json"
        });

        body.Should().Contain(alias).And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_UnknownOutStatisticField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryClusters", new
        {
            algorithm = "kmeans",
            k = 2,
            returnHullPerCluster = true,
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"nonexistent_stat\",\"outStatisticFieldName\":\"stat_count\"}]",
            f = "json"
        });

        body.Should().Contain("nonexistent_stat").And.Contain("outStatistics");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_NumericStatisticOnTextField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryClusters", new
        {
            algorithm = "kmeans",
            k = 2,
            returnHullPerCluster = true,
            outStatistics = "[{\"statisticType\":\"avg\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"avg_name\"}]",
            f = "json"
        });

        body.Should().Contain("name").And.Contain("numeric");
    }

    [IntegrationTheory]
    [InlineData("clusterGeometry")]
    [InlineData("geometry")]
    [InlineData("featureCount")]
    [InlineData("clusterId")]
    [InlineData("_inputCount")]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_ReservedOutStatisticAlias_ReturnsBadRequest(string alias)
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryClusters", new
        {
            algorithm = "kmeans",
            k = 2,
            returnHullPerCluster = true,
            outStatistics = $"[{{\"statisticType\":\"count\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"{alias}\"}}]",
            f = "json"
        });

        body.Should().Contain(alias).And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_UnknownCarryField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            carryFields = "nonexistent_carry",
            f = "json"
        });

        body.Should().Contain("nonexistent_carry").And.Contain("carryFields");
    }

    [IntegrationTheory]
    [InlineData("objectid")]
    [InlineData("attributes")]
    [InlineData("geometry")]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_ReservedCarryField_ReturnsBadRequest(string carryField)
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            carryFields = carryField,
            f = "json"
        });

        body.Should().Contain(carryField).And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_UnknownOutStatisticField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"nonexistent_stat\",\"outStatisticFieldName\":\"stat_count\"}]",
            f = "json"
        });

        body.Should().Contain("nonexistent_stat").And.Contain("outStatistics");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_NumericStatisticOnTextField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            outStatistics = "[{\"statisticType\":\"sum\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"sum_name\"}]",
            f = "json"
        });

        body.Should().Contain("name").And.Contain("numeric");
    }

    [IntegrationTheory]
    [InlineData("objectId")]
    [InlineData("attributes")]
    [InlineData("geometry")]
    [InlineData("matchCount")]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_ReservedOutStatisticAlias_ReturnsBadRequest(string alias)
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            outStatistics = $"[{{\"statisticType\":\"count\",\"onStatisticField\":\"related_id\",\"outStatisticFieldName\":\"{alias}\"}}]",
            f = "json"
        });

        body.Should().Contain(alias).And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_OutStatisticAliasCollidingWithCarryField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            carryFields = "name",
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"related_id\",\"outStatisticFieldName\":\"name\"}]",
            f = "json"
        });

        body.Should().Contain("name").And.Contain("collides");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_DuplicateOutStatisticAlias_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"related_id\",\"outStatisticFieldName\":\"dup_alias\"},{\"statisticType\":\"max\",\"onStatisticField\":\"related_id\",\"outStatisticFieldName\":\"DUP_ALIAS\"}]",
            f = "json"
        });

        body.Should().Contain("DUP_ALIAS").And.Contain("Duplicate");
    }

    [IntegrationTheory]
    [InlineData("featureCount")]
    [InlineData("bufferGeometry")]
    [InlineData("geometry")]
    [InlineData("clusterGeometry")]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_ReservedGroupByField_ReturnsBadRequest(string groupByField)
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            groupByFields = groupByField,
            f = "json"
        });

        body.Should().Contain(groupByField).And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_PerFeatureObjectIdGroupByField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = false,
            groupByFields = "objectid",
            f = "json"
        });

        body.Should().Contain("objectid").And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_OutStatisticAliasCollidingWithGroupByField_ReturnsBadRequest()
    {
        var body = await PostRestAnalyticsExpectingBadRequestAsync("queryBufferAggregate", new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            groupByFields = "category",
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"CATEGORY\"}]",
            f = "json"
        });

        body.Should().Contain("CATEGORY").And.Contain("collides");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Operation(Operations.QueryClusters)]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task Analytics_MaskedField_IsRefusedLikeAnUnknownField()
    {
        const string averageOfMaskedField =
            "[{\"statisticType\":\"avg\",\"onStatisticField\":\"name\",\"outStatisticFieldName\":\"average\"}]";
        (string Operation, object Body)[] requests =
        [
            ("queryDensity", new { mode = "hex", cellSize = 50000, weightField = "name", f = "json" }),
            ("queryClusters", new
            {
                algorithm = "dbscan", eps = 50000, minPoints = 1, returnHullPerCluster = true, outStatistics = averageOfMaskedField, f = "json"
            }),
            ("queryBufferAggregate", new
            {
                distance = 500, unit = "meters", dissolve = true, outStatistics = averageOfMaskedField, f = "json"
            }),
        ];
        var fixture = await StartSeededFixtureAsync();
        var layer = fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId];

        await using var mask = await CallerReadPolicy.RestrictAsync(
            fixture.Services, layer.Metadata.Name, ReadRestriction.FieldMask);

        foreach (var (operation, body) in requests)
        {
            (await PostRestAnalyticsExpectingBadRequestAsync(fixture.Client, operation, body))
                .Should().Contain("Unknown field").And.NotContain("numeric", operation);
        }
    }

    private Task<string> PostRestAnalyticsExpectingBadRequestAsync(string operation, object requestBody)
        => PostRestAnalyticsExpectingBadRequestAsync(_client, operation, requestBody);

    private static async Task<string> PostRestAnalyticsExpectingBadRequestAsync(HttpClient client, string operation, object requestBody)
    {
        var payload = JsonSerializer.Serialize(requestBody);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{operation}",
            content);

        await response.AssertGeoServicesErrorAsync(400);
        return await response.Content.ReadAsStringAsync();
    }
}
