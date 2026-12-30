// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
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
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 50000,
            weightField = "name",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_UnknownWeightField_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 50000,
            weightField = "nonexistent_weight",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_UnknownGroupByField_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 500,
            unit = "meters",
            dissolve = true,
            groupByFields = "nonexistent_group",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTheory]
    [InlineData("objectid")]
    [InlineData("geometry")]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_ReservedCarryField_ReturnsBadRequest(string carryField)
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "intersects",
            carryFields = carryField,
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTheory]
    [InlineData("objectId")]
    [InlineData("geometry")]
    [InlineData("matchCount")]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_ReservedOutStatisticAlias_ReturnsBadRequest(string alias)
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "intersects",
            outStatistics = $"[{{\"statisticType\":\"count\",\"onStatisticField\":\"related_id\",\"outStatisticFieldName\":\"{alias}\"}}]",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content);

        await response.AssertGeoServicesErrorAsync(400);
    }
}
