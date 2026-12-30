// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.SpatialAnalytics;

[Collection("Database")]
[Protocol(TestProtocols.SpatialAnalytics)]
public sealed class SpatialAnalyticsOgcTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static async Task AssertSpatialAnalyticsFeatureCollectionAsync(
        HttpResponseMessage response, string expectedOperation)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        root.GetProperty("features").ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("metadata").GetProperty("operation").GetString().Should().Be(expectedOperation);
    }

    // ---------- Clusters mirror ----------

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    public async Task OgcClusters_Dbscan_ReturnsFeatureCollection()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/clusters",
            JsonBody(new { algorithm = "dbscan", eps = 50000, minPoints = 1 }));

        await AssertSpatialAnalyticsFeatureCollectionAsync(response, "cluster");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    public async Task OgcClusters_OmitAlgorithm_DefaultsToDbscan()
    {
        // The OGC clusters contract documents `algorithm` as optional with a
        // default of "dbscan"; omitting it must resolve to DBSCAN rather than
        // returning a 400. The DBSCAN-specific parameters (eps, minPoints) are
        // still required and supplied here.
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/clusters",
            JsonBody(new { eps = 50000, minPoints = 1 }));

        await AssertSpatialAnalyticsFeatureCollectionAsync(response, "cluster");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    public async Task OgcClusters_MissingEps_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/clusters",
            JsonBody(new { algorithm = "dbscan", minPoints = 1 }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    public async Task OgcClusters_InvalidCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.PostAsync(
            "/ogc/features/collections/99999/clusters",
            JsonBody(new { algorithm = "dbscan", eps = 50000, minPoints = 1 }));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---------- Spatial join mirror ----------

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    public async Task OgcSpatialJoin_Intersects_ReturnsFeatureCollection()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/spatial-join",
            JsonBody(new { joinLayerId = 1, predicate = "intersects" }));

        await AssertSpatialAnalyticsFeatureCollectionAsync(response, "spatial-join");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    public async Task OgcSpatialJoin_MissingJoinLayer_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/spatial-join",
            JsonBody(new { predicate = "intersects" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    public async Task OgcSpatialJoin_InvalidCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.PostAsync(
            "/ogc/features/collections/99999/spatial-join",
            JsonBody(new { joinLayerId = 1, predicate = "intersects" }));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---------- Buffer aggregate mirror ----------

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    public async Task OgcBufferAggregate_Dissolve_ReturnsFeatureCollection()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/buffer-aggregate",
            JsonBody(new { distance = 500, unit = "meters", dissolve = true }));

        await AssertSpatialAnalyticsFeatureCollectionAsync(response, "buffer-aggregate");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    public async Task OgcBufferAggregate_MissingDistance_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/buffer-aggregate",
            JsonBody(new { unit = "meters", dissolve = true }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    public async Task OgcBufferAggregate_InvalidCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.PostAsync(
            "/ogc/features/collections/99999/buffer-aggregate",
            JsonBody(new { distance = 500, unit = "meters", dissolve = true }));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---------- Density mirror ----------

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/density")]
    public async Task OgcDensity_HexGrid_ReturnsFeatureCollection()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/density",
            JsonBody(new { mode = "hexGrid", cellSize = 20000 }));

        await AssertSpatialAnalyticsFeatureCollectionAsync(response, "density");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/density")]
    public async Task OgcDensity_MissingCellSize_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/density",
            JsonBody(new { mode = "hexGrid" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/density")]
    public async Task OgcDensity_InvalidCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.PostAsync(
            "/ogc/features/collections/99999/density",
            JsonBody(new { mode = "hexGrid", cellSize = 20000 }));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/density")]
    public async Task OgcDensity_NonNumericWeightField_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/density",
            JsonBody(new { mode = "hexGrid", cellSize = 20000, weightField = "name" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("weightField").And.Contain("numeric");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/density")]
    public async Task OgcDensity_UnknownWeightField_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/density",
            JsonBody(new { mode = "hexGrid", cellSize = 20000, weightField = "nonexistent_weight" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("nonexistent_weight").And.Contain("weightField");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    public async Task OgcBufferAggregate_UnknownGroupByField_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/buffer-aggregate",
            JsonBody(new { distance = 500, unit = "meters", dissolve = true, groupByFields = "nonexistent_group" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("nonexistent_group").And.Contain("groupByFields");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    public async Task OgcBufferAggregate_NumericStatisticOnTextField_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/buffer-aggregate",
            JsonBody(new
            {
                distance = 500,
                unit = "meters",
                dissolve = true,
                outStatistics = new[]
                {
                    new { statisticType = "sum", onStatisticField = "name", outStatisticFieldName = "sum_name" },
                },
            }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("name").And.Contain("numeric");
    }

    [IntegrationTheory]
    [InlineData("bufferGeometry")]
    [InlineData("featureCount")]
    [InlineData("_inputCount")]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    public async Task OgcBufferAggregate_ReservedOutStatisticAlias_ReturnsBadRequest(string alias)
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/buffer-aggregate",
            JsonBody(new
            {
                distance = 500,
                unit = "meters",
                dissolve = true,
                outStatistics = new[]
                {
                    new { statisticType = "count", onStatisticField = "name", outStatisticFieldName = alias },
                },
            }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(alias).And.Contain("reserved");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    public async Task OgcClusters_NumericStatisticOnTextField_ReturnsBadRequest()
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/clusters",
            JsonBody(new
            {
                algorithm = "kmeans",
                k = 2,
                returnHullPerCluster = true,
                outStatistics = new[]
                {
                    new { statisticType = "sum", onStatisticField = "name", outStatisticFieldName = "sum_name" },
                },
            }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("name").And.Contain("numeric");
    }

    [IntegrationTheory]
    [InlineData("clusterGeometry")]
    [InlineData("featureCount")]
    [InlineData("clusterId")]
    [InlineData("_inputCount")]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    public async Task OgcClusters_ReservedOutStatisticAlias_ReturnsBadRequest(string alias)
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/clusters",
            JsonBody(new
            {
                algorithm = "kmeans",
                k = 2,
                returnHullPerCluster = true,
                outStatistics = new[]
                {
                    new { statisticType = "count", onStatisticField = "name", outStatisticFieldName = alias },
                },
            }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(alias).And.Contain("reserved");
    }

    [IntegrationTheory]
    [InlineData("objectid")]
    [InlineData("attributes")]
    [InlineData("geometry")]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    public async Task OgcSpatialJoin_ReservedCarryField_ReturnsBadRequest(string carryField)
    {
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/spatial-join",
            JsonBody(new { joinLayerId = 1, predicate = "intersects", carryFields = carryField }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(carryField).And.Contain("reserved");
    }
}
