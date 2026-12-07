// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerQueryDateBinsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerQueryDateBinsTests : IClassFixture<FeatureServerQueryDateBinsFixture>
{
    private const string MonthBin = """{"calendarBin":{"unit":"month"}}""";
    private static readonly string DateBinsPath =
        $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins";

    private readonly WebAppFixture _fixture;

    public FeatureServerQueryDateBinsTests(FeatureServerQueryDateBinsFixture wrapper)
    {
        _fixture = wrapper.App;
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_CalendarBin_ReturnsBins()
    {
        var bin = JsonSerializer.Serialize(new
        {
            calendarBin = new { unit = "month" }
        });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.TryGetProperty("features", out var features).Should().BeTrue();
        features.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_MissingBinField_ReturnsBadRequest()
    {
        var bin = JsonSerializer.Serialize(new
        {
            calendarBin = new { unit = "month" }
        });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?bin={Uri.EscapeDataString(bin)}&f=json");

        await AssertBadRequestDetailAsync(response, "binField parameter is required");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_MissingBin_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&f=json");

        await AssertBadRequestDetailAsync(response, "bin parameter is required");
    }

    [IntegrationTheory]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    [InlineData("""[{"statisticType":5,"onStatisticField":"objectid","outStatisticFieldName":"n"}]""")]
    [InlineData("""[{"statisticType":"count","onStatisticField":["objectid"],"outStatisticFieldName":"n"}]""")]
    [InlineData("""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{"name":"n"}}]""")]
    public async Task QueryDateBins_WronglyTypedOutStatisticsMember_ReturnsBadRequest(string value)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString("""{"calendarBin":{"unit":"month"}}""")}&outStatistics={Uri.EscapeDataString(value)}&f=json");

        await AssertBadRequestDetailAsync(response, "Invalid outStatistics parameter");
    }

    private static async Task AssertBadRequestDetailAsync(HttpResponseMessage response, string expectedDetail)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString())
            .Should().Contain(expectedDetail);
    }

    [IntegrationTheory]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    [InlineData("years")]
    [InlineData("fortnight")]
    public async Task QueryDateBins_UnknownCalendarUnit_ReturnsBadRequest(string unit)
    {
        var bin = JsonSerializer.Serialize(new { calendarBin = new { unit } });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        content.Should().Contain("calendarBin.unit").And.Contain(unit).And.Contain("is not supported; use one of: year, quarter");
    }

    [IntegrationTheory]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    [InlineData("""{"calendarBin":{"unit":["day"]}}""")]
    [InlineData("""{"fixedBin":{"intervalCount":"1","intervalUnit":"days"}}""")]
    [InlineData("""{"fixedBin":{"intervalCount":1,"intervalUnit":7}}""")]
    public async Task QueryDateBins_WronglyTypedBinMember_ReturnsBadRequest(string bin)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString())
            .Should().Contain("Invalid bin parameter");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_InvalidService_ReturnsNotFound()
    {
        var bin = JsonSerializer.Serialize(new
        {
            calendarBin = new { unit = "month" }
        });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/nonexistent/FeatureServer/0/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_MonthCalendarBin_ReturnsExactBucketCounts()
    {
        // A check that "features" is a JSON array is not enough: the bucket counts must
        // reflect the seeded timestamps.
        // tests/seed/server.yaml layer 0 has 5 features with `timestamp`:
        //   2022-12-31T23:00:00Z (objectid 4)             -> 2022-12 bucket
        //   2023-01-02T00:00:00Z, 2023-01-05T12:00:00Z,
        //   2023-01-20T00:00:00Z (objectids 1, 2, 5)       -> 2023-01 bucket (count 3)
        //   2023-02-10T00:00:00Z (objectid 3, NULL geometry) -> 2023-02 bucket
        // queryDateBins groups on the raw timestamp attribute with no geometry filter,
        // so the NULL-geometry feature (objectid 3) still counts.
        var bin = JsonSerializer.Serialize(new { calendarBin = new { unit = "month" } });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var features = document.RootElement.GetProperty("features");

        var countsByMonth = ExtractCountsByYearMonth(features);

        countsByMonth.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            ["2022-12"] = 1,
            ["2023-01"] = 3,
            ["2023-02"] = 1,
        });
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_YearCalendarBin_ReturnsExactBucketCounts()
    {
        var bin = JsonSerializer.Serialize(new { calendarBin = new { unit = "year" } });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var features = document.RootElement.GetProperty("features");

        var countsByYear = ExtractCountsByYearMonth(features, yearOnly: true);

        countsByYear.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            ["2022"] = 1,
            ["2023"] = 4,
        });
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_UnknownBinField_ReturnsBadRequest()
    {
        using var response = await _fixture.Client.GetAsync(
            $"{DateBinsPath}?binField=missing_time_field&bin={Uri.EscapeDataString(MonthBin)}&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_UnsupportedOutputFormat_ReturnsBadRequest()
    {
        using var response = await _fixture.Client.GetAsync(
            $"{DateBinsPath}?binField=timestamp&bin={Uri.EscapeDataString(MonthBin)}&f=xml");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(-1)]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBinsPost_NonPositiveFixedInterval_ReturnsBadRequest(int intervalCount)
    {
        var bin = JsonSerializer.Serialize(new { fixedBin = new { intervalCount, intervalUnit = "days" } });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["binField"] = "timestamp",
            ["bin"] = bin,
        });

        using var response = await _fixture.Client.PostAsync(DateBinsPath, form);

        await response.AssertGeoServicesErrorAsync(400);
        (await response.Content.ReadAsStringAsync()).Should().Contain("intervalCount must be a positive integer");
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_UnknownStatisticField_ReturnsBadRequest()
    {
        const string statistics = """[{"statisticType":"count","onStatisticField":"missing_field","outStatisticFieldName":"n"}]""";
        using var response = await _fixture.Client.GetAsync(
            $"{DateBinsPath}?binField=timestamp&bin={Uri.EscapeDataString(MonthBin)}&outStatistics={Uri.EscapeDataString(statistics)}&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_NoMatchingFeatures_ReturnsNoBuckets()
    {
        using var response = await _fixture.Client.GetAsync(
            $"{DateBinsPath}?binField=timestamp&bin={Uri.EscapeDataString(MonthBin)}&where={Uri.EscapeDataString("name = 'no-matching-feature'")}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
    }

    private static Dictionary<string, long> ExtractCountsByYearMonth(JsonElement features, bool yearOnly = false)
    {
        var result = new Dictionary<string, long>();
        foreach (var attributes in features.EnumerateArray().Select(feature => feature.GetProperty("attributes")))
        {
            var boundary = attributes.GetProperty("boundary");
            var count = attributes.GetProperty("count").GetInt64();

            var timestamp = boundary.ValueKind switch
            {
                JsonValueKind.String => DateTimeOffset.Parse(boundary.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                JsonValueKind.Number => DateTimeOffset.FromUnixTimeMilliseconds(boundary.GetInt64()),
                _ => throw new InvalidOperationException($"Unexpected boundary value kind: {boundary.ValueKind}")
            };

            var key = yearOnly
                ? timestamp.Year.ToString(CultureInfo.InvariantCulture)
                : timestamp.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            result[key] = count;
        }

        return result;
    }

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBinsPost_ValidRequest_ReturnsBins()
    {
        var bin = JsonSerializer.Serialize(new
        {
            calendarBin = new { unit = "year" }
        });

        var payload = JsonSerializer.Serialize(new
        {
            binField = "timestamp",
            bin,
            f = "json"
        });

        using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins",
            payloadContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.TryGetProperty("features", out var features).Should().BeTrue();
        features.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTheory]
    [InlineData(1, "months", "calendarBin")]
    [InlineData(1, "years", "calendarBin")]
    [InlineData(1, "fortnights", "seconds, minutes, hours, days or weeks")]
    [InlineData(int.MaxValue, "days", "too large")]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public async Task QueryDateBins_FixedBinInvalidUnitOrOverflow_IsRejected(int count, string unit, string expectedHint)
    {
        // Unsupported or overflowing fixed-bin intervals must fail with 400 rather than binning by days or throwing.
        var bin = JsonSerializer.Serialize(new
        {
            fixedBin = new { intervalCount = count, intervalUnit = unit }
        });

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryDateBins?binField=timestamp&bin={Uri.EscapeDataString(bin)}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        content.Should().Contain(expectedHint);
    }
}
