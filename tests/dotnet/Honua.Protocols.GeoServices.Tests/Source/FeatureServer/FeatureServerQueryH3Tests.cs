// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerQueryH3Tests : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture;

    public FeatureServerQueryH3Tests(WebAppFixture fixture)
    {
        _fixture = fixture;
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_ValidResolution_ReturnsOkOrCapabilityError()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=7&f=json");

        // The test database may not have h3-pg installed, so accept OK, 501 (missing), or 503 (transient)
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotImplemented, HttpStatusCode.ServiceUnavailable);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        // a capability error is now signalled as HTTP 200 +
        // {"error":{...}}, so distinguish success from a capability
        // error by the presence of an "error" member, not the HTTP status.
        var isError = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out _);
        if (response.StatusCode == HttpStatusCode.OK && !isError)
        {
            root.TryGetProperty("features", out var features).Should().BeTrue();
            features.ValueKind.Should().Be(JsonValueKind.Array);
        }
        else
        {
            // Capability unavailable: a GeoServices error body (200 + {"error"}) or a legacy 501/503.
            (isError ||
             response.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.ServiceUnavailable)
                .Should().BeTrue("a non-success H3 response must be a capability error");
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_MissingResolution_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_InvalidResolution_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=20&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_InvalidService_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/rest/services/nonexistent/FeatureServer/0/queryH3?resolution=7&f=json");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_ValidRequest_ReturnsOkOrCapabilityError()
    {
        var payload = JsonSerializer.Serialize(new
        {
            resolution = 7,
            f = "json"
        });

        using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
            payloadContent);

        // Accept OK (h3-pg available), 501 (missing), or 503 (transient)
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotImplemented, HttpStatusCode.ServiceUnavailable);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        // a capability error is now HTTP 200 + {"error":{...}}
        //; branch on the "error" member, not the HTTP status.
        var isError = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out _);
        if (response.StatusCode == HttpStatusCode.OK && !isError)
        {
            root.TryGetProperty("features", out var features).Should().BeTrue();
            features.ValueKind.Should().Be(JsonValueKind.Array);
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_NegativeResolution_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=-1&f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("message").GetString().Should().Be("Bad Request");
        var details = error.GetProperty("details").EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        details.Should().Contain("Invalid resolution");
        details.Should().Contain(detail => detail != null && detail.Contains("resolution must be between", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_WithKRingDistance_ReturnsOkOrCapabilityError()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=7&kRingDistance=1&f=json");

        // kRingDistance=1 is valid; outcome depends on h3-pg availability
        await AssertH3SuccessOrCapabilityErrorAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_KRingDistanceZero_ReturnsOkOrCapabilityError()
    {
        // kRingDistance=0 is valid and should take the non-kRing code path
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=7&kRingDistance=0&f=json");

        await AssertH3SuccessOrCapabilityErrorAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3_ExcessiveKRingDistance_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=7&kRingDistance=99&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithOutStatisticsArray_ReturnsOkOrCapabilityError()
    {
        // Verify that a POST body with a native JSON array for outStatistics is accepted
        // (regression test: TryReadRequestValuesAsync flattens JSON arrays into StringValues)
        var payload = JsonSerializer.Serialize(new
        {
            resolution = 7,
            outStatistics = new[]
            {
                new { statisticType = "count", onStatisticField = "objectid", outStatisticFieldName = "cnt" }
            },
            f = "json"
        });

        using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
            payloadContent);

        // Accept OK (h3-pg available), 501 (missing), or 503 (transient) — but NOT 400
        await AssertH3SuccessOrCapabilityErrorAsync(response);
    }

    private static async Task AssertH3SuccessOrCapabilityErrorAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotImplemented, HttpStatusCode.ServiceUnavailable);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
        {
            // Request validation already ran; the shared Community fixture returns 402 and hosts without h3-pg return 501/503.
            error.GetProperty("code").GetInt32().Should().BeOneOf(402, 501, 503);
            return;
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        root.GetProperty("features").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithSpatialAggregationSummaries_ReturnsSdkSummaryResponse()
    {
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(new SpatialAggregationSummaryFeatureReader());
        await fixture.InitializeAsync();
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                requestId = "summary-smoke",
                resolution = new { indexResolution = 7, model = "h3" },
                summaries = new object[]
                {
                    new { id = "featureCount", kind = "count", title = "Features" },
                    new { id = "byCategory", kind = "category", field = "category", limit = 5 },
                    new { id = "valueHistogram", kind = "histogram", field = "rating", bins = 2, min = 0, max = 100 },
                    new
                    {
                        id = "valueRanges",
                        kind = "range",
                        field = "rating",
                        ranges = new[]
                        {
                            new { id = "low", label = "Low", min = 0, max = 50, includeMin = true, includeMax = false },
                            new { id = "high", label = "High", min = 50, max = 100, includeMin = true, includeMax = true }
                        }
                    }
                },
                groupBy = new[] { new { field = "category", alias = "category" } },
                include = new { cells = true, totals = true },
                page = new { limit = 10 },
                f = "json"
            });

            using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
                payloadContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;
            root.GetProperty("schemaVersion").GetString().Should().Be("honua.spatial-aggregation.v1");
            root.GetProperty("requestId").GetString().Should().Be("summary-smoke");
            root.GetProperty("index").GetProperty("model").GetProperty("id").GetString().Should().Be("h3");
            root.GetProperty("metadata").GetProperty("widgets").GetArrayLength().Should().BeGreaterThan(0);
            root.GetProperty("totals").TryGetProperty("featureCount", out _).Should().BeTrue();
            root.GetProperty("totals").TryGetProperty("byCategory", out _).Should().BeTrue();
            root.GetProperty("totals").TryGetProperty("valueHistogram", out _).Should().BeTrue();
            root.GetProperty("totals").TryGetProperty("valueRanges", out _).Should().BeTrue();

            var firstCell = root.GetProperty("cells").EnumerateArray().Should().ContainSingle().Subject;
            var cellSummaries = firstCell.GetProperty("summaries");
            cellSummaries.GetProperty("featureCount").GetProperty("value").GetInt64().Should().Be(3);
            cellSummaries.GetProperty("byCategory").GetProperty("buckets").GetArrayLength().Should().BeGreaterThan(0);
            cellSummaries.GetProperty("valueHistogram").GetProperty("buckets").GetArrayLength().Should().Be(2);
            cellSummaries.GetProperty("valueRanges").GetProperty("buckets").GetArrayLength().Should().Be(2);
            root.GetProperty("groups").GetArrayLength().Should().BeGreaterThan(0);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithHistogramSummariesAndNoTotals_ResolvesCellBounds()
    {
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(new SpatialAggregationSummaryFeatureReader());
        await fixture.InitializeAsync();
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                resolution = 7,
                summaries = new object[]
                {
                    new { id = "valueHistogram", kind = "histogram", field = "rating", bins = 2 }
                },
                include = new { cells = true, totals = false },
                f = "json"
            });

            using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
                payloadContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;
            root.TryGetProperty("totals", out _).Should().BeFalse();
            var firstCell = root.GetProperty("cells").EnumerateArray().Should().ContainSingle().Subject;
            firstCell.GetProperty("summaries").GetProperty("valueHistogram").GetProperty("buckets").GetArrayLength().Should().Be(2);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithLargeCountSummary_PreservesIntegerPrecision()
    {
        const long preciseCount = 9_007_199_254_740_993L;
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(new SpatialAggregationSummaryFeatureReader(preciseCount, preciseCount));
        await fixture.InitializeAsync();
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                resolution = 7,
                summaries = new object[]
                {
                    new { id = "featureCount", kind = "count", title = "Features" }
                },
                include = new { cells = true, totals = true },
                f = "json"
            });

            using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
                payloadContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            var preciseCountJson = preciseCount.ToString(CultureInfo.InvariantCulture);
            content.Should().Contain($"\"value\":{preciseCountJson}");
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            var totalValue = root.GetProperty("totals").GetProperty("featureCount").GetProperty("value");
            totalValue.GetRawText().Should().Be(preciseCountJson);
            totalValue.GetInt64().Should().Be(preciseCount);
            var firstCell = root.GetProperty("cells").EnumerateArray().Should().ContainSingle().Subject;
            var cellValue = firstCell.GetProperty("summaries").GetProperty("featureCount").GetProperty("value");
            cellValue.GetRawText().Should().Be(preciseCountJson);
            cellValue.GetInt64().Should().Be(preciseCount);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithCategorySummaryExceedingMaxGroupedRows_ReportsExactNullAndOtherCounts()
    {
        const long expectedNullCount = 15L;
        const long totalLayerRows = 2_019L;
        const long expectedOtherCount = totalLayerRows - (3 * 2L) - expectedNullCount;

        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(CreateCategoryOverflowReader(expectedNullCount, totalLayerRows));
        await fixture.InitializeAsync();
        try
        {
            using var payloadContent = new StringContent(CreateCategoryOverflowPayload(), Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
                payloadContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var categoryTotal = document.RootElement.GetProperty("totals").GetProperty("byCategory");
            categoryTotal.GetProperty("buckets").GetArrayLength().Should().Be(3);
            categoryTotal.GetProperty("nullCount").GetInt64().Should().Be(expectedNullCount);
            categoryTotal.GetProperty("otherCount").GetInt64().Should().Be(expectedOtherCount);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithResolutionOnQueryStringAndWhereInBody_MergesParameters()
    {
        var reader = new SpatialAggregationSummaryFeatureReader();
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(reader);
        await fixture.InitializeAsync();
        try
        {
            var payload = JsonSerializer.Serialize(new { where = "category='test'" });
            using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=7&f=json",
                payloadContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
            document.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
            reader.LastH3Query.Should().NotBeNull();
            reader.LastH3Query!.Value.Resolution.Should().Be(7);
            reader.LastFeatureQuery.Should().NotBeNull();
            reader.LastFeatureQuery!.Value.Where.Should().Be("category='test'");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_WithDuplicateParameterInQueryAndBody_BodyTakesPrecedence()
    {
        var reader = new SpatialAggregationSummaryFeatureReader();
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(reader);
        await fixture.InitializeAsync();
        try
        {
            var payload = JsonSerializer.Serialize(new { resolution = 7 });
            using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3?resolution=3&f=json",
                payloadContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
            reader.LastH3Query.Should().NotBeNull();
            reader.LastH3Query!.Value.Resolution.Should().Be(7);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_SummariesWithExactCellPageFit_ReportsCompleteWithoutDegradedWarning()
    {
        var reader = new SpatialAggregationSummaryFeatureReader { ReturnedCellCount = 2 };
        var fixture = CreateH3SummaryFixture(reader);
        await fixture.InitializeAsync();
        try
        {
            const string payload =
                """{"resolution":7,"summaries":[{"id":"featureCount","kind":"count","title":"Features"}],"include":{"cells":true,"totals":true},"page":{"limit":2},"f":"json"}""";
            using var document = await PostQueryH3JsonAsync(fixture, payload);
            var root = document.RootElement;
            root.GetProperty("cells").GetArrayLength().Should().Be(2);
            reader.LastH3Query!.Value.MaxCells.Should().Be(3);
            var progressive = root.GetProperty("metadata").GetProperty("progressive");
            progressive.GetProperty("status").GetString().Should().Be("complete");
            progressive.TryGetProperty("refinement", out _).Should().BeFalse();
            root.TryGetProperty("page", out _).Should().BeFalse();
            root.TryGetProperty("degraded", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_SummariesWithUnknownGroupByField_ReturnsBadRequest()
    {
        var fixture = CreateH3SummaryFixture(new SpatialAggregationSummaryFeatureReader());
        await fixture.InitializeAsync();
        try
        {
            const string payload =
                """{"resolution":7,"summaries":[{"id":"featureCount","kind":"count"}],"groupBy":[{"field":"nonexistent_field"}],"f":"json"}""";
            using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
                payloadContent);

            await response.AssertGeoServicesErrorAsync(400);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_SummariesWithNonBooleanFlags_ReturnsBadRequest()
    {
        var fixture = CreateH3SummaryFixture(new SpatialAggregationSummaryFeatureReader());
        await fixture.InitializeAsync();
        try
        {
            string[] payloads =
            [
                """{"resolution":7,"summaries":[{"id":"featureCount","kind":"count"}],"include":{"cells":"false"},"f":"json"}""",
                """{"resolution":7,"summaries":[{"id":"valueRanges","kind":"range","field":"rating","ranges":[{"id":"r","min":0,"max":10,"includeMax":"true"}]}],"f":"json"}""",
                """{"resolution":7,"summaries":[{"id":"byCategory","kind":"category","field":"category","includeOther":"true"}],"f":"json"}"""
            ];

            foreach (var payload in payloads)
            {
                using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
                var response = await fixture.Client.PostAsync(
                    $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
                    payloadContent);

                await response.AssertGeoServicesErrorAsync(400);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_SingleValueHistogramSummary_ReturnsSingleClosedBucketForTotalsAndCells()
    {
        var reader = new SpatialAggregationSummaryFeatureReader { HistogramMin = 5d, HistogramMax = 5d };
        var fixture = CreateH3SummaryFixture(reader);
        await fixture.InitializeAsync();
        try
        {
            const string withTotalsPayload =
                """{"resolution":7,"summaries":[{"id":"valueHistogram","kind":"histogram","field":"rating","bins":4}],"include":{"cells":true,"totals":true},"f":"json"}""";
            using var doc = await PostQueryH3JsonAsync(fixture, withTotalsPayload);
            doc.RootElement.TryGetProperty("degraded", out _).Should().BeFalse();
            var totalBucket = doc.RootElement.GetProperty("totals").GetProperty("valueHistogram").GetProperty("buckets")
                .EnumerateArray().Should().ContainSingle().Subject;
            AssertSingleValueHistogramBucket(totalBucket, expectedValue: 5d, expectedCount: 4L);
            var cellBucket = doc.RootElement.GetProperty("cells")[0].GetProperty("summaries").GetProperty("valueHistogram")
                .GetProperty("buckets").EnumerateArray().Should().ContainSingle().Subject;
            AssertSingleValueHistogramBucket(cellBucket, expectedValue: 5d, expectedCount: 3L);

            const string cellsOnlyPayload =
                """{"resolution":7,"summaries":[{"id":"valueHistogram","kind":"histogram","field":"rating","bins":4}],"include":{"cells":true,"totals":false},"f":"json"}""";
            using var cellsOnlyDoc = await PostQueryH3JsonAsync(fixture, cellsOnlyPayload);
            cellsOnlyDoc.RootElement.TryGetProperty("degraded", out _).Should().BeFalse();
            var cellsOnlyBucket = cellsOnlyDoc.RootElement.GetProperty("cells")[0].GetProperty("summaries")
                .GetProperty("valueHistogram").GetProperty("buckets").EnumerateArray().Should().ContainSingle().Subject;
            AssertSingleValueHistogramBucket(cellsOnlyBucket, expectedValue: 5d, expectedCount: 3L);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryH3)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryH3")]
    public async Task QueryH3Post_GroupedSummariesExceedingLimit_AppendsDegradedTruncationReason()
    {
        var reader = new SpatialAggregationSummaryFeatureReader { GroupedRowCount = 105 };
        var fixture = CreateH3SummaryFixture(reader);
        await fixture.InitializeAsync();
        try
        {
            const string payload =
                """{"resolution":7,"summaries":[{"id":"featureCount","kind":"count"}],"groupBy":[{"field":"category"}],"include":{"cells":false,"totals":true},"f":"json"}""";
            using var document = await PostQueryH3JsonAsync(fixture, payload);
            var root = document.RootElement;
            root.GetProperty("groups").GetArrayLength().Should().Be(100);
            reader.LastGroupedStatisticsQuery!.Value.Limit.Should().Be(101);
            var degraded = root.GetProperty("degraded").EnumerateArray().Select(item => item.GetProperty("reason").GetString()).ToArray();
            degraded.Should().Contain(reason => reason != null && reason.Contains("truncated", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateH3SummaryFixture(IFeatureReader reader)
        => new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IH3CapabilityChecker>(new AlwaysAvailableH3Checker())
            .ReplaceService<IFeatureReader>(reader);

    private static async Task<JsonDocument> PostQueryH3JsonAsync(WebAppFixture fixture, string payload)
    {
        using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryH3",
            payloadContent);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static void AssertSingleValueHistogramBucket(JsonElement bucket, double expectedValue, long expectedCount)
    {
        bucket.GetProperty("min").GetDouble().Should().Be(expectedValue);
        bucket.GetProperty("max").GetDouble().Should().Be(expectedValue);
        bucket.GetProperty("includeMin").GetBoolean().Should().BeTrue();
        bucket.GetProperty("includeMax").GetBoolean().Should().BeTrue();
        bucket.GetProperty("count").GetInt64().Should().Be(expectedCount);
    }

    private static string CreateCategoryOverflowPayload()
        => JsonSerializer.Serialize(new
        {
            resolution = 7,
            where = "objectid >= 1",
            summaries = new object[]
            {
                new { id = "byCategory", kind = "category", field = "category", limit = 3, orderBy = "count-desc" }
            },
            include = new { cells = false, totals = true },
            f = "json"
        });

    private static SpatialAggregationSummaryFeatureReader CreateCategoryOverflowReader(
        long expectedNullCount,
        long totalLayerRows)
        => new(
            onCount: query =>
            {
                var sql = query.SqlFilter?.Sql ?? string.Empty;
                sql.Should().Contain("objectid");
                return sql.Contains("IS NULL", StringComparison.OrdinalIgnoreCase) &&
                       sql.Contains("category", StringComparison.OrdinalIgnoreCase)
                    ? expectedNullCount
                    : totalLayerRows;
            },
            onStatistics: query => BuildCappedCategoryRows(query, rowCount: 1_000, countPerCategory: 2L));

    private static ImmutableArray<IReadOnlyDictionary<string, object?>> BuildCappedCategoryRows(
        FeatureQuery query,
        int rowCount,
        long countPerCategory)
    {
        var groupField = query.GroupByFields!.Value[0];
        var countAlias = query.OutStatistics!.Value[0].OutStatisticFieldName;
        var builder = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>(rowCount);
        for (var i = 0; i < rowCount; i++)
        {
            builder.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [groupField] = $"cat-{i:D4}",
                [countAlias] = countPerCategory
            });
        }

        return builder.MoveToImmutable();
    }

    private sealed class AlwaysAvailableH3Checker : IH3CapabilityChecker
    {
        public Task<bool?> IsH3AvailableAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<bool?>(true);
    }

    private sealed class SpatialAggregationSummaryFeatureReader : IFeatureReader
    {
        private readonly long _totalCount;
        private readonly long _cellCount;
        private readonly Func<FeatureQuery, long>? _onCount;
        private readonly Func<FeatureQuery, ImmutableArray<IReadOnlyDictionary<string, object?>>>? _onStatistics;

        public int ReturnedCellCount { get; init; } = 1;
        public double HistogramMin { get; init; }
        public double HistogramMax { get; init; } = 100d;
        public int GroupedRowCount { get; init; } = 1;

        public FeatureQuery? LastFeatureQuery { get; private set; }
        public FeatureQuery? LastGroupedStatisticsQuery { get; private set; }
        public H3AggregationQuery? LastH3Query { get; private set; }

        public SpatialAggregationSummaryFeatureReader(long totalCount = 5L, long cellCount = 3L)
        {
            _totalCount = totalCount;
            _cellCount = cellCount;
        }

        public SpatialAggregationSummaryFeatureReader(
            Func<FeatureQuery, long> onCount,
            Func<FeatureQuery, ImmutableArray<IReadOnlyDictionary<string, object?>>> onStatistics)
            : this()
        {
            _onCount = onCount;
            _onStatistics = onStatistics;
        }

        public Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(_onCount is not null ? _onCount(query) : 4L);

        public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
            int layerId,
            FeatureQuery query,
            CancellationToken cancellationToken = default)
        {
            if (_onStatistics is not null)
            {
                return Task.FromResult(_onStatistics(query));
            }

            if (query.GroupByFields is { IsDefaultOrEmpty: false } groupByFields)
            {
                LastGroupedStatisticsQuery = query;
                var countAlias = query.OutStatistics?.FirstOrDefault().OutStatisticFieldName ?? "count";
                var takeCount = query.Limit is > 0 ? Math.Min(GroupedRowCount, query.Limit.Value) : GroupedRowCount;
                var groupedRows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>(takeCount);
                for (var i = 0; i < takeCount; i++)
                {
                    groupedRows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        [groupByFields[0]] = i == 0 ? "test" : $"group_{i}",
                        [countAlias] = 2L
                    });
                }

                return Task.FromResult(groupedRows.MoveToImmutable());
            }

            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var statistic in query.OutStatistics ?? ImmutableArray<StatisticDefinition>.Empty)
            {
                row[statistic.OutStatisticFieldName] = statistic.StatisticType switch
                {
                    StatisticType.Count => (object)_totalCount,
                    StatisticType.Sum => 42d,
                    StatisticType.Avg => 8.4d,
                    StatisticType.Min => HistogramMin,
                    StatisticType.Max => HistogramMax,
                    _ => 0d
                };
            }

            return Task.FromResult(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(row));
        }

        public Task<TemporalExtentResult?> GetTemporalExtentAsync(
            int layerId,
            string fieldName,
            TemporalPropertyType propertyType,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
            int layerId,
            FeatureQuery query,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
            int layerId,
            FeatureQuery query,
            DateBinDefinition dateBin,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
            int layerId,
            FeatureQuery query,
            BinDefinition binDefinition,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
            int layerId,
            FeatureQuery query,
            H3AggregationQuery h3Query,
            CancellationToken cancellationToken = default)
        {
            LastFeatureQuery = query;
            LastH3Query = h3Query;
            if (h3Query.SummaryDefinitions is { IsDefaultOrEmpty: false } summaryDefinitions
                && summaryDefinitions.Any(summary => summary.Kind == SpatialAggregationSummaryKind.Histogram && (!summary.HistogramMin.HasValue || !summary.HistogramMax.HasValue)))
            {
                throw new InvalidOperationException("Histogram cell summaries must have finite bounds before query execution.");
            }

            var cellHistogramJson = BuildCellHistogramJson(h3Query);
            var takeCount = h3Query.MaxCells is > 0 ? Math.Min(ReturnedCellCount, h3Query.MaxCells.Value) : ReturnedCellCount;
            var rows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>(takeCount);
            for (var i = 0; i < takeCount; i++)
            {
                rows.Add(CreateCellRow(i, cellHistogramJson));
            }

            return Task.FromResult(rows.MoveToImmutable());
        }

        private string BuildCellHistogramJson(H3AggregationQuery h3Query)
        {
            var histogramSummary = h3Query.SummaryDefinitions is { IsDefaultOrEmpty: false } summaryDefinitions
                ? summaryDefinitions.FirstOrDefault(summary => summary.Kind == SpatialAggregationSummaryKind.Histogram)
                : default;
            return histogramSummary is { HistogramMin: { } hMin, HistogramMax: { } hMax } && hMin.CompareTo(hMax) == 0
                ? string.Format(CultureInfo.InvariantCulture, "{{\"kind\":\"histogram\",\"buckets\":[{{\"min\":{0},\"max\":{1},\"count\":{2},\"includeMin\":true,\"includeMax\":true}}]}}", hMin, hMax, _cellCount)
                : "{\"kind\":\"histogram\",\"buckets\":[{\"min\":0,\"max\":50,\"count\":1,\"includeMin\":true,\"includeMax\":false},{\"min\":50,\"max\":100,\"count\":2,\"includeMin\":true,\"includeMax\":true}]}";
        }

        private Dictionary<string, object?> CreateCellRow(int index, string cellHistogramJson)
            => new(StringComparer.OrdinalIgnoreCase)
            {
                ["cellIndex"] = index == 0 ? "8928308280fffff" : $"8928308280fff{index:x2}",
                ["cellGeometry"] = "{\"type\":\"Polygon\",\"coordinates\":[[[-122.5,37.5],[-122.4,37.5],[-122.4,37.6],[-122.5,37.6],[-122.5,37.5]]]}",
                ["featureCount"] = _cellCount,
                ["byCategory"] = "{\"kind\":\"category\",\"buckets\":[{\"value\":\"test\",\"count\":3}],\"otherCount\":0,\"nullCount\":0}",
                ["valueHistogram"] = cellHistogramJson,
                ["valueRanges"] = "{\"kind\":\"range\",\"buckets\":[{\"id\":\"low\",\"label\":\"Low\",\"min\":0,\"max\":50,\"count\":1,\"includeMin\":true,\"includeMax\":false},{\"id\":\"high\",\"label\":\"High\",\"min\":50,\"max\":100,\"count\":2,\"includeMin\":true,\"includeMax\":true}]}"
            };
    }
}
