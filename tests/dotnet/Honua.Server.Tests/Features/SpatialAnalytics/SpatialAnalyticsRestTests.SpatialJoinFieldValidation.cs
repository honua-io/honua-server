// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.SpatialAnalytics;

public sealed partial class SpatialAnalyticsRestTests
{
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
}
