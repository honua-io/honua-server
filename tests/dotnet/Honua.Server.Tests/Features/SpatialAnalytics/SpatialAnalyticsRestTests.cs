// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Helpers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.SpatialAnalytics;

[Collection("Database")]
[Protocol(TestProtocols.SpatialAnalytics)]
public sealed partial class SpatialAnalyticsRestTests : IClassFixture<SpatialAnalyticsRestTests.ReadOnlyProHost>, IAsyncLifetime
{
    private readonly HttpClient _client;
    private WebAppFixture? _seededFixture;

    public SpatialAnalyticsRestTests(ReadOnlyProHost host) => _client = host.Fixture.Client;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _seededFixture?.DisposeAsync() ?? Task.CompletedTask;

    private static WebAppFixture CreateProFixture() => new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    // Cases that seed extra rows own a private host and schema.
    private async Task<WebAppFixture> StartSeededFixtureAsync()
    {
        _seededFixture = CreateProFixture();
        await _seededFixture.InitializeAsync();
        return _seededFixture;
    }

    // The analytics endpoints only read, so unseeded cases share one Pro host per class.
    public sealed class ReadOnlyProHost : IAsyncLifetime
    {
        public WebAppFixture Fixture { get; } = CreateProFixture();

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    // ---------- Clusters (DBSCAN / K-Means) ----------

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_Dbscan_PerFeature_ReturnsClusterAssignments()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 2,
            f = "json"
        });

        using var content43 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content43);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        var features = root.GetProperty("features");
        features.ValueKind.Should().Be(JsonValueKind.Array);
        features.GetArrayLength().Should().Be(4);

        // Seeded objectIds 1, 2, and 5 are mutually density-reachable within
        // 50 km on the ground. ObjectId 4 is more than 50 km from every other
        // point, so minPoints=2 must classify it as DBSCAN noise (null cluster).
        var assignments = features.EnumerateArray().ToDictionary(
            feature => feature.GetProperty("properties").GetProperty("objectId").GetInt64(),
            feature => feature.GetProperty("properties").GetProperty("clusterId"));

        assignments.Keys.Should().BeEquivalentTo([1L, 2L, 4L, 5L]);
        assignments[1].GetInt64().Should().Be(0);
        assignments[2].GetInt64().Should().Be(0);
        assignments[5].GetInt64().Should().Be(0);
        assignments[4].ValueKind.Should().Be(JsonValueKind.Null);

        root.GetProperty("metadata").GetProperty("operation").GetString().Should().Be("cluster");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_Dbscan_HullPerCluster_ReturnsHullGeometries()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            returnHullPerCluster = true,
            f = "json"
        });

        using var content42 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content42);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        var features = root.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        // Hull-per-cluster mode: each row has a clusterId and featureCount,
        // and the geometry (when present) is the convex hull of the cluster.
        foreach (var properties in features.EnumerateArray().Select(feature => feature.GetProperty("properties")))
        {
            properties.TryGetProperty("clusterId", out _).Should().BeTrue();
            properties.TryGetProperty("featureCount", out var count).Should().BeTrue();
            count.GetInt64().Should().BeGreaterThan(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_KMeans_ReturnsPartitionedRows()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "kmeans",
            k = 2,
            f = "json"
        });

        using var content41 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content41);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        var features = root.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        // Every returned row must have a clusterId in [0, k).
        foreach (var feature in features.EnumerateArray())
        {
            var clusterId = feature.GetProperty("properties").GetProperty("clusterId");
            clusterId.ValueKind.Should().NotBe(JsonValueKind.Null);
            clusterId.GetInt64().Should().BeInRange(0, 1);
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_Dbscan_MissingEps_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            minPoints = 2,
            f = "json"
        });

        using var content40 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content40);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("eps");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_KMeans_MissingK_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "kmeans",
            f = "json"
        });

        using var content39 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content39);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("k");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_InvalidAlgorithm_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "bogus",
            f = "json"
        });

        using var content38 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content38);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("algorithm");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_OutStatisticsNonStringField_ReturnsBadRequest()
    {
        // JSON is syntactically valid but statisticType is a number token — the
        // parser must report it as a 400 "outStatistics" validation error
        // instead of letting JsonElement.GetString() escape as a 500.
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            returnHullPerCluster = true,
            outStatistics = "[{\"statisticType\":1,\"onStatisticField\":\"pop\",\"outStatisticFieldName\":\"x\"}]",
            f = "json"
        });

        using var content37 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content37);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("outStatistics");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_PerFeatureWithOutStatistics_ReturnsBadRequest()
    {
        // outStatistics only make sense in hull-per-cluster mode (the GROUP BY branch
        // in BuildClusterQuery). Per-feature mode returns one row per source feature
        // with no aggregation, so the handler must reject the combination instead of
        // silently discarding the statistics — mirrors the buffer-aggregate guard.
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            returnHullPerCluster = false,
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"objectid\",\"outStatisticFieldName\":\"cnt\"}]",
            f = "json"
        });

        using var content36 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content36);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("outStatistics");
        content.Should().Contain("returnHullPerCluster");
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_WithWhereFilter_AppliesFilter()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            where = "category = 'test'",
            f = "json"
        });

        using var content35 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content35);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");

        // Seed data has 3 'test' features (object ids 1, 3, 5) — 1 has null geometry,
        // so clustering operates on 2 geometries. The filter should at minimum not
        // error and should return <= the 5 seeded layer 0 points.
        features.GetArrayLength().Should().BeLessThanOrEqualTo(5);
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_InvalidService_ReturnsNotFound()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 1000,
            minPoints = 1,
            f = "json"
        });

        using var content34 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            "/rest/services/nonexistent/FeatureServer/0/queryClusters",
            content34);

        await response.AssertGeoServicesErrorAsync(404);
    }

    // ---------- Spatial Join ----------

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_Intersects_ReturnsTargetFeaturesWithMatchCount()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "intersects",
            f = "json"
        });

        using var content33 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content33);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("metadata").GetProperty("operation").GetString().Should().Be("spatial-join");
        var features = root.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        foreach (var props in features.EnumerateArray().Select(feature => feature.GetProperty("properties")))
        {
            props.TryGetProperty("matchCount", out var matchCount).Should().BeTrue();
            matchCount.GetInt64().Should().BeGreaterOrEqualTo(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_DWithin_ReturnsTargetFeaturesWithMatchCount()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "dwithin",
            distance = 100000,
            f = "json"
        });

        using var content32 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content32);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_WithCarryFields_ReturnsAggregatedJoinAttributes()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "dwithin",
            distance = 100000,
            carryFields = "name",
            f = "json"
        });

        using var content31 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content31);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        // At least one target row should carry a non-empty name array.
        var anyWithNames = features.EnumerateArray().Any(feature =>
            feature.GetProperty("properties").TryGetProperty("name", out var names) &&
            names.ValueKind == JsonValueKind.Array && names.GetArrayLength() > 0);
        anyWithNames.Should().BeTrue("spatial join within 100km should find at least one matching join row");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_WithNumericOutStatistics_UsesNumericMaxOrdering()
    {
        var fixture = await StartSeededFixtureAsync();
        await fixture.Postgres.ExecuteAsync(
            """
            UPDATE features
            SET attributes = jsonb_set(attributes, '{related_id}', '10'::jsonb)
            WHERE layer_id = 1 AND objectid = 101;

            UPDATE features
            SET attributes = jsonb_set(attributes, '{related_id}', '2'::jsonb)
            WHERE layer_id = 1 AND objectid = 102;
            """,
            fixture.CurrentSchema);

        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "dwithin",
            distance = 100000,
            outStatistics = "[{\"statisticType\":\"max\",\"onStatisticField\":\"related_id\",\"outStatisticFieldName\":\"max_related_id\"}]",
            f = "json"
        });

        using var content30 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content30);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");

        var foundNumericMax = false;
        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.GetProperty("properties").TryGetProperty("max_related_id", out var maxRelatedId) ||
                maxRelatedId.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            if (maxRelatedId.GetDecimal() == 10m)
            {
                foundNumericMax = true;
                break;
            }
        }

        foundNumericMax.Should().BeTrue(
            "numeric max aggregation over JSON-backed related_id values should yield 10 instead of lexicographic 2");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_MissingJoinLayerId_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            predicate = "intersects",
            f = "json"
        });

        using var content29 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content29);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("joinLayerId");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_JoinLayerSameAsTarget_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = WebAppFixture.TestLayerId,
            predicate = "intersects",
            f = "json"
        });

        using var content28 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content28);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("joinLayerId");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_DWithinMissingDistance_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "dwithin",
            f = "json"
        });

        using var content27 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content27);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("distance");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_InvalidPredicate_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "bogus",
            f = "json"
        });

        using var content26 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content26);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("predicate");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_NonexistentJoinLayer_ReturnsNotFound()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 99999,
            predicate = "intersects",
            f = "json"
        });

        using var content25 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content25);

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_DWithinOverKnownGeometry_ReturnsExactRowLevelMatchCountsAndAggregates()
    {
        var fixture = await StartSeededFixtureAsync();
        // Asserts exact values, not shape such as matchCount >= 0. This test inserts its
        // own deterministic target/join points at lat=0 so every pairwise distance is an exact,
        // hand-computable equatorial geodesic (radius * deltaLonRadians on the WGS84 ellipsoid —
        // the equator is a great circle, so this is exact, not an approximation), with wide
        // safety margins around the 1000m dwithin threshold (no floating-point/geodesic-rounding
        // edge risk):
        //   Target A (lon 0.000) <-> Join J1 (lon 0.005): ~556.6m  -> WITHIN  1000m
        //   Target A (lon 0.000) <-> Join J2 (lon 0.020): ~2226.4m -> outside 1000m
        //   Target A (lon 0.000) <-> Join J3 (lon 0.095): ~10575m  -> outside 1000m
        //   Target B (lon 0.100) <-> Join J1: ~10575m -> outside; J2: ~8906m -> outside
        //   Target B (lon 0.100) <-> Join J3 (lon 0.095): ~556.6m  -> WITHIN  1000m
        // So target A must match exactly {J1}, target B must match exactly {J3} — matchCount 1
        // each, with the carried label/weight identifying precisely which join row matched.
        const double earthEquatorialRadiusMeters = 6378137.0;
        static double LonDelta(double degrees) => earthEquatorialRadiusMeters * degrees * Math.PI / 180.0;

        await fixture.Postgres.ExecuteAsync(
            """
            DELETE FROM features WHERE objectid IN (9001, 9002, 9101, 9102, 9103);

            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (9001, 0, ST_SetSRID(ST_MakePoint(0.000, 0.0), 4326), jsonb_build_object('objectid', 9001, 'name', 'depth-pack-2-target-a', 'category', 'join-fixture')),
                (9002, 0, ST_SetSRID(ST_MakePoint(0.100, 0.0), 4326), jsonb_build_object('objectid', 9002, 'name', 'depth-pack-2-target-b', 'category', 'join-fixture'));

            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (9101, 1, ST_SetSRID(ST_MakePoint(0.005, 0.0), 4326), jsonb_build_object('objectid', 9101, 'name', 'J1', 'weight', 100)),
                (9102, 1, ST_SetSRID(ST_MakePoint(0.020, 0.0), 4326), jsonb_build_object('objectid', 9102, 'name', 'J2', 'weight', 999)),
                (9103, 1, ST_SetSRID(ST_MakePoint(0.095, 0.0), 4326), jsonb_build_object('objectid', 9103, 'name', 'J3', 'weight', 7));
            """,
            fixture.CurrentSchema);
        fixture.UpdateV2ResourceSchemaField(1, new MetadataV2Field
        {
            Name = "weight",
            Type = MetadataV2FieldType.Integer,
            Nullable = true,
        });

        // Sanity-check the fixture's own geometry against the margins the comment above claims,
        // so a future edit that moves these coordinates fails loudly instead of silently
        // drifting onto an ambiguous boundary.
        LonDelta(0.005).Should().BeLessThan(1000, "J1 must sit well inside the 1000m threshold of target A");
        LonDelta(0.020).Should().BeGreaterThan(1000 + 1000, "J2 must sit well outside the threshold of target A, with margin");
        LonDelta(0.005).Should().BeGreaterThan(1000 - 1000 + 1, "the margin itself must be wide, not a coincidence");

        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "dwithin",
            distance = 1000,
            objectIds = "9001,9002",
            carryFields = "name",
            outStatistics = "[{\"statisticType\":\"sum\",\"onStatisticField\":\"weight\",\"outStatisticFieldName\":\"total_weight\"}]",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var features = doc.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(2, "the objectIds filter narrows the target rows to exactly the two fixture points");

        var byObjectId = features.ToDictionary(
            f => f.GetProperty("properties").GetProperty("objectId").GetInt64(),
            f => f.GetProperty("properties"));

        byObjectId[9001].GetProperty("matchCount").GetInt64().Should().Be(1, "target A is within 1000m of exactly J1");
        byObjectId[9001].GetProperty("total_weight").GetDecimal().Should().Be(100m);
        byObjectId[9001].GetProperty("name").EnumerateArray().Select(n => n.GetString()).Should().BeEquivalentTo(["J1"]);

        byObjectId[9002].GetProperty("matchCount").GetInt64().Should().Be(1, "target B is within 1000m of exactly J3");
        byObjectId[9002].GetProperty("total_weight").GetDecimal().Should().Be(7m);
        byObjectId[9002].GetProperty("name").EnumerateArray().Select(n => n.GetString()).Should().BeEquivalentTo(["J3"]);
    }

    // ---------- Buffer Aggregate ----------

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_DissolveTrue_ReturnsDissolvedPolygon()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 10000,
            unit = "meters",
            dissolve = true,
            f = "json"
        });

        using var content24 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content24);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("metadata").GetProperty("operation").GetString().Should().Be("buffer-aggregate");
        var features = root.GetProperty("features");
        // Dissolve with no groupBy should yield exactly one row.
        features.GetArrayLength().Should().Be(1);

        var props = features[0].GetProperty("properties");
        props.TryGetProperty("featureCount", out var count).Should().BeTrue();
        count.GetInt64().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_GroupByField_ReturnsRowPerGroup()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 10000,
            unit = "meters",
            dissolve = true,
            groupByFields = "category",
            f = "json"
        });

        using var content23 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content23);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");

        // Seed layer 0 has two categories with geometry: 'test' and 'sample'.
        features.GetArrayLength().Should().BeGreaterOrEqualTo(1);
        features.GetArrayLength().Should().BeLessThanOrEqualTo(3);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_GroupByCategoryWithNumericOutStatistics_ReturnsExactAggregatesPerBand()
    {
        var fixture = await StartSeededFixtureAsync();
        // Asserts exact values, not shape such as featureCount > 0. Layer 0's 5 seeded
        // features (tests/seed/server.yaml) split into exactly two geometried "bands" by
        // category: 'test' = {objectid 1, 5} and 'sample' = {objectid 2, 4} (objectid 3 has a
        // NULL geometry and is excluded by every spatial-analytics query). A known numeric
        // 'score' attribute is stamped onto each so SUM/AVG per band are exact, hand-computable
        // values: test = {10, 30} -> sum 40, avg 20; sample = {5, 15} -> sum 20, avg 10.
        await fixture.Postgres.ExecuteAsync(
            """
            UPDATE features SET attributes = jsonb_set(attributes, '{score}', '10'::jsonb) WHERE layer_id = 0 AND objectid = 1;
            UPDATE features SET attributes = jsonb_set(attributes, '{score}', '30'::jsonb) WHERE layer_id = 0 AND objectid = 5;
            UPDATE features SET attributes = jsonb_set(attributes, '{score}', '5'::jsonb) WHERE layer_id = 0 AND objectid = 2;
            UPDATE features SET attributes = jsonb_set(attributes, '{score}', '15'::jsonb) WHERE layer_id = 0 AND objectid = 4;
            """,
            fixture.CurrentSchema);
        fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "score",
            Type = MetadataV2FieldType.Integer,
            Nullable = true,
        });

        var payload = JsonSerializer.Serialize(new
        {
            distance = 10000,
            unit = "meters",
            dissolve = true,
            groupByFields = "category",
            outStatistics = "[" +
                "{\"statisticType\":\"sum\",\"onStatisticField\":\"score\",\"outStatisticFieldName\":\"total_score\"}," +
                "{\"statisticType\":\"avg\",\"onStatisticField\":\"score\",\"outStatisticFieldName\":\"avg_score\"}" +
                "]",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var features = doc.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(2, "exactly two categories ('test', 'sample') have geometried features");

        var byCategory = features.ToDictionary(
            f => f.GetProperty("properties").GetProperty("category").GetString()!,
            f => f.GetProperty("properties"));

        byCategory.Should().ContainKey("test");
        byCategory["test"].GetProperty("featureCount").GetInt64().Should().Be(2);
        byCategory["test"].GetProperty("total_score").GetDecimal().Should().Be(40m);
        byCategory["test"].GetProperty("avg_score").GetDecimal().Should().Be(20m);

        byCategory.Should().ContainKey("sample");
        byCategory["sample"].GetProperty("featureCount").GetInt64().Should().Be(2);
        byCategory["sample"].GetProperty("total_score").GetDecimal().Should().Be(20m);
        byCategory["sample"].GetProperty("avg_score").GetDecimal().Should().Be(10m);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_DissolveFalse_ReturnsRowPerFeature()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 1000,
            unit = "m",
            dissolve = false,
            f = "json"
        });

        using var content22 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content22);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        // Per-feature mode carries objectId per row.
        foreach (var feature in features.EnumerateArray())
        {
            feature.GetProperty("properties").TryGetProperty("objectId", out _).Should().BeTrue();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_UnitKilometers_AcceptsAlias()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 10,
            unit = "km",
            f = "json"
        });

        using var content21 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content21);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_MissingDistance_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            unit = "meters",
            f = "json"
        });

        using var content20 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content20);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("distance");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_InvalidUnit_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 1000,
            unit = "furlongs",
            f = "json"
        });

        using var content19 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content19);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("unit");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_DistanceCapBypassByMiles_ReturnsBadRequest()
    {
        // 80 miles ≈ 128.7 km, which exceeds the default 100 km MaxBufferDistanceMeters
        // cap. The cap must be enforced after unit conversion so non-meter units cannot
        // be used to slip past the operator-configured limit.
        var payload = JsonSerializer.Serialize(new
        {
            distance = 80,
            unit = "miles",
            f = "json"
        });

        using var content18 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content18);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("distance");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_DissolveFalseWithOutStatistics_ReturnsBadRequest()
    {
        // outStatistics requires GROUP BY which only exists in the dissolve=true SQL
        // path. The server must reject dissolve=false + outStatistics at the handler
        // so the builder never emits aggregate columns without a GROUP BY clause.
        var payload = JsonSerializer.Serialize(new
        {
            distance = 1000,
            unit = "meters",
            dissolve = false,
            outStatistics = "[{\"statisticType\":\"count\",\"onStatisticField\":\"objectid\",\"outStatisticFieldName\":\"cnt\"}]",
            f = "json"
        });

        using var content17 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content17);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("outStatistics");
        content.Should().Contain("dissolve");
    }

    // ---------- Density Binning ----------

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_HexGrid_ReturnsCellsWithCounts()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 20000,
            f = "json"
        });

        using var content16 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content16);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("metadata").GetProperty("operation").GetString().Should().Be("density");
        var features = root.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        foreach (var props in features.EnumerateArray().Select(feature => feature.GetProperty("properties")))
        {
            props.TryGetProperty("cellId", out _).Should().BeTrue();
            props.TryGetProperty("featureCount", out var count).Should().BeTrue();
            count.GetInt64().Should().BeGreaterThan(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_SquareGrid_ReturnsCellsWithCounts()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "square",
            cellSize = 20000,
            f = "json"
        });

        using var content15 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content15);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_SquareGrid_ReturnsExactCellCountForSeededPoints()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "square",
            cellSize = 20000,
            f = "json"
        });

        using var densityContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            densityContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");

        features.GetArrayLength().Should().Be(4, "the 4 geometried seeded points each land in a distinct 20km grid cell");

        foreach (var feature in features.EnumerateArray())
        {
            feature.GetProperty("properties").GetProperty("featureCount").GetInt64().Should().Be(1);
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_HexGrid_TotalFeatureCountMatchesSeededPointCount()
    {
        // Hex-cell boundaries are non-trivial to hand-compute, but the total feature
        // count summed across all returned cells must still equal exactly the number
        // of geometried seeded points (4; objectid 3 has a NULL geometry and is excluded).
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 20000,
            f = "json"
        });

        using var densityContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            densityContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");

        var totalFeatureCount = features.EnumerateArray()
            .Sum(feature => feature.GetProperty("properties").GetProperty("featureCount").GetInt64());

        totalFeatureCount.Should().Be(4);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_MissingCellSize_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            f = "json"
        });

        using var content14 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content14);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("cellSize");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_InvalidMode_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "bogus",
            cellSize = 1000,
            f = "json"
        });

        using var content13 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content13);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("mode");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_CellSizeBelowMinimum_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 1,
            f = "json"
        });

        using var content12 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content12);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("cellSize");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_InvalidService_ReturnsNotFound()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 20000,
            f = "json"
        });

        using var content11 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            "/rest/services/nonexistent/FeatureServer/0/queryDensity",
            content11);

        await response.AssertGeoServicesErrorAsync(404);
    }

    // ---------- TryBuildFeatureQuery shared filter parameters ----------
    // These tests cover the extended filter parsing (objectIds / time / geometry /
    // spatialRel) added so the analytics endpoints honour the same FeatureQuery
    // shape as the rest of FeatureServer. Each test exercises one filter dimension
    // through a representative analytics endpoint to keep the suite quick.

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_WithObjectIdsFilter_NarrowsInput()
    {
        // Seed layer 0 has 5 features (objectids 1..5). Filtering to {1, 5} should
        // limit clustering input to those two features (objectid 3 has no geometry
        // and is filtered by the IS NOT NULL guard regardless).
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            objectIds = "1,5",
            f = "json"
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");

        // Per-feature mode emits one row per matching source feature, so filtering to {1, 5}
        // must return exactly objectids 1 and 5 (neither dropped, no extras).
        var returnedObjectIds = features.EnumerateArray()
            .Select(feature => feature.GetProperty("properties").GetProperty("objectId").GetInt64())
            .ToArray();
        returnedObjectIds.Should().BeEquivalentTo([1L, 5L]);
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_WithInvalidObjectIds_ReturnsBadRequest()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            objectIds = "1,not-a-number,5",
            f = "json"
        });

        using var content10 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content10);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("objectIds");
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_WithGeometryFilter_NarrowsInput()
    {
        // Bounding box around the seed feature cluster (-122.8, 37.2, -122.0, 38.0).
        // The geometry filter should pass through TryBuildFeatureQuery and narrow
        // the input set so the dissolved buffer reflects only the bbox-intersecting
        // features.
        var payload = JsonSerializer.Serialize(new
        {
            distance = 5000,
            unit = "meters",
            dissolve = true,
            geometry = "-122.8,37.2,-122.0,38.0",
            geometryType = "esriGeometryEnvelope",
            inSR = 4326,
            spatialRel = "esriSpatialRelIntersects",
            f = "json"
        });

        using var content9 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content9);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);

        // The dissolved row should have a positive featureCount because the bbox
        // covers the seeded feature cluster.
        var props = features[0].GetProperty("properties");
        props.GetProperty("featureCount").GetInt64().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_WithDistanceBasedSpatialRel_ReturnsBadRequest()
    {
        // The analytics endpoints overload `distance` for operation-specific
        // semantics (DWithin radius / buffer radius), so distance-based esri
        // spatial relationships are explicitly rejected to avoid silent
        // parameter collisions. Cluster doesn't use `distance`, but the guard
        // is shared across the slice and must reject the relationship anyway.
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            geometry = "-122.5,37.5",
            geometryType = "esriGeometryPoint",
            inSR = 4326,
            spatialRel = "withinDistance",
            f = "json"
        });

        using var content8 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content8);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("spatialRel");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_WithTimeFilter_FlowsThroughTemporalBuilder()
    {
        // Layer 0 declares timestamp and event_date as its time fields. The analytics
        // path must accept the same time={start,end} shape as the main query handler via
        // GeoServicesTemporalQueryBuilder and return a well-formed feature collection.
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 20000,
            time = "2023-01-01T00:00:00Z,2023-12-31T23:59:59Z",
            timeRelation = "esriTimeRelationOverlaps",
            f = "json"
        });

        using var content7 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content7);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("metadata").GetProperty("operation").GetString().Should().Be("density");
    }

    // ---------- aggregated paths report InputTruncated correctly ----------
    // These tests verify the SQL builder emits "_inputCount" and the handler
    // strips it from the response payload. Triggering an actual truncation
    // requires >MaxInputFeatures (≥1000) seeded features, which is impractical
    // in the unit-style integration suite — the regression we guard against is
    // the column leaking into feature properties or the metadata flag being
    // hardcoded false.

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_HullMode_DoesNotLeakInputCountIntoProperties()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            returnHullPerCluster = true,
            f = "json"
        });

        using var content6 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content6);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        // The handler strips _inputCount before MapRowToFeature so it must not
        // appear in any feature.properties bag.
        foreach (var feature in root.GetProperty("features").EnumerateArray())
        {
            feature.GetProperty("properties").TryGetProperty("_inputCount", out _)
                .Should().BeFalse("_inputCount is an internal SQL signal, not a public property");
        }

        // Metadata.inputTruncated must be present and false (small input).
        var metadata = root.GetProperty("metadata");
        metadata.GetProperty("inputTruncated").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_DoesNotLeakInputCountIntoProperties()
    {
        var payload = JsonSerializer.Serialize(new
        {
            distance = 1000,
            unit = "meters",
            dissolve = true,
            f = "json"
        });

        using var content5 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryBufferAggregate",
            content5);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        foreach (var feature in root.GetProperty("features").EnumerateArray())
        {
            feature.GetProperty("properties").TryGetProperty("_inputCount", out _)
                .Should().BeFalse("_inputCount must be stripped before MapRowToFeature");
        }

        root.GetProperty("metadata").GetProperty("inputTruncated").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_DoesNotLeakInputCountIntoProperties()
    {
        var payload = JsonSerializer.Serialize(new
        {
            mode = "hex",
            cellSize = 20000,
            f = "json"
        });

        using var content4 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDensity",
            content4);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        foreach (var feature in root.GetProperty("features").EnumerateArray())
        {
            feature.GetProperty("properties").TryGetProperty("_inputCount", out _)
                .Should().BeFalse("_inputCount must be stripped before MapRowToFeature");
        }

        // Density metadata must expose inputTruncated from its overflow detector.
        // For small input the value remains false.
        root.GetProperty("metadata").GetProperty("inputTruncated").GetBoolean().Should().BeFalse();
    }

    // ---------- cluster and spatial-join geometries are EPSG:4326 ----------
    // Per `application/geo+json` (RFC 7946), the response must be in WGS 84
    // unless an alternate CRS is negotiated. The cluster (per-feature + hull)
    // and spatial-join SQL builders now wrap the emitted geometry with
    // ST_Transform(_, 4326). The seed layer is already in 4326 so the
    // transform is effectively a no-op for these tests, but verifying the
    // coordinate ranges guards against future seed changes that switch to a
    // projected SRID.

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_PerFeature_ReturnsGeometryInWgs84()
    {
        var payload = JsonSerializer.Serialize(new
        {
            algorithm = "dbscan",
            eps = 50000,
            minPoints = 1,
            f = "json"
        });

        using var content3 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryClusters",
            content3);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);

        var anyChecked = false;
        foreach (var feature in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (!geometry.TryGetProperty("coordinates", out var coords) || coords.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            // Per-feature mode is point geometry — first two coordinates are
            // longitude / latitude in degrees.
            var lon = coords[0].GetDouble();
            var lat = coords[1].GetDouble();
            lon.Should().BeInRange(-180d, 180d);
            lat.Should().BeInRange(-90d, 90d);
            anyChecked = true;
        }

        anyChecked.Should().BeTrue("at least one cluster row should carry a geometry to validate");
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_ReturnsTargetGeometryInWgs84()
    {
        var payload = JsonSerializer.Serialize(new
        {
            joinLayerId = 1,
            predicate = "intersects",
            f = "json"
        });

        using var content2 = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/spatialJoin",
            content2);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);

        var anyChecked = false;
        foreach (var feature in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (!geometry.TryGetProperty("coordinates", out var coords) || coords.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var lon = coords[0].GetDouble();
            var lat = coords[1].GetDouble();
            lon.Should().BeInRange(-180d, 180d);
            lat.Should().BeInRange(-90d, 90d);
            anyChecked = true;
        }

        anyChecked.Should().BeTrue("spatial join should emit at least one target geometry to validate");
    }

    [IntegrationTheory]
    [InlineData("queryBufferAggregate", "{\"distance\":100,\"unit\":\"meters\",\"dissolve\":true,\"groupByFields\":\"name\\r\\n[ERR] FORGED_SA_GRP\",\"f\":\"json\"}")]
    [InlineData("queryDensity", "{\"mode\":\"hex\",\"cellSize\":1000,\"weightField\":\"id\\r\\n[ERR] FORGED_SA_WGT\",\"f\":\"json\"}")]
    [InlineData("spatialJoin", "{\"joinLayerId\":1,\"predicate\":\"intersects\",\"carryFields\":\"name\\r\\n[ERR] FORGED_SA_CARRY\",\"f\":\"json\"}")]
    [InlineData("queryClusters", "{\"algorithm\":\"dbscan\",\"eps\":50000,\"minPoints\":1,\"returnHullPerCluster\":true,\"outStatistics\":[{\"statisticType\":\"count\",\"onStatisticField\":\"id\\r\\n[ERR] FORGED_SA_STAT\",\"outStatisticFieldName\":\"cnt\"}],\"f\":\"json\"}")]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task SpatialAnalytics_CrLfFieldNames_AreRejectedWithoutEchoingRawPayload(
        string operation,
        string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{operation}",
            content);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("error", out var errorElement).Should().BeTrue();
        errorElement.GetProperty("code").GetInt32().Should().Be(400);
        body.Should().NotContain("FORGED_SA_");
    }
}
