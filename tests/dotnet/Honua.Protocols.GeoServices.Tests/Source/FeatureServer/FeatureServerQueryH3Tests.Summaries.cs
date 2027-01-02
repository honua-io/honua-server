// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerQueryH3Tests
{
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
}
