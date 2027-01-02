// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerTemporalTests : IClassFixture<WebAppFixture>
{
    private readonly HttpClient _client;

    public FeatureServerTemporalTests(WebAppFixture fixture)
    {
        _client = fixture.CreateClient();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_SingleTimeInstant_UnixTimestamp_ReturnsMatchingFeatures()
    {
        // Arrange
        var testDate = new DateTime(2024, 6, 15, 14, 30, 0, DateTimeKind.Utc);
        var unixTimestamp = ((DateTimeOffset)testDate).ToUnixTimeMilliseconds();
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={unixTimestamp}&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var result = JsonDocument.Parse(content);

        result.RootElement.TryGetProperty("features", out var featuresElement).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([4L]);

        // All returned features should intersect the queried instant based on timeInfo (timestamp -> event_date).
        foreach (var feature in featuresElement.EnumerateArray())
        {
            feature.TryGetProperty("attributes", out var attributes).Should().BeTrue();

            var start = TryReadTemporal(attributes, "timestamp");
            start.Should().NotBeNull("Feature should include timestamp attribute");

            var end = TryReadTemporal(attributes, "event_date") ?? start;

            var startValue = start!.Value;
            var endValue = end!.Value;

            (startValue <= testDate && endValue >= testDate).Should().BeTrue(
                $"Feature should have temporal range containing {testDate:o}");
        }
    }

    private static DateTimeOffset? TryReadTemporal(JsonElement attributes, string propertyName)
    {
        if (!attributes.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String when DateTimeOffset.TryParse(value.GetString(), out var parsed) => parsed,
            JsonValueKind.Number when value.TryGetInt64(out var unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs),
            _ => null
        };
    }

    private static long? TryReadObjectId(JsonElement feature)
    {
        if (!feature.TryGetProperty("attributes", out var attributes))
        {
            return null;
        }

        if (attributes.TryGetProperty("objectid", out var objectId) ||
            attributes.TryGetProperty("OBJECTID", out objectId))
        {
            if (objectId.ValueKind == JsonValueKind.Number && objectId.TryGetInt64(out var numericId))
            {
                return numericId;
            }

            if (objectId.ValueKind == JsonValueKind.String &&
                long.TryParse(objectId.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            {
                return parsedId;
            }
        }

        return null;
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_SingleTimeInstant_ISO8601_ReturnsMatchingFeatures()
    {
        // Arrange
        var testDate = new DateTime(2024, 6, 15, 14, 30, 0, DateTimeKind.Utc);
        var isoString = testDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act
        var encodedTime = Uri.EscapeDataString(isoString);
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={encodedTime}&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var result = JsonDocument.Parse(content);

        result.RootElement.TryGetProperty("features", out _).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([4L]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeParsing_UsesInvariantCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var overrideCulture = new CultureInfo("en-GB");
            CultureInfo.CurrentCulture = overrideCulture;
            CultureInfo.CurrentUICulture = overrideCulture;

            var serviceId = WebAppFixture.TestServiceId;
            var layerId = WebAppFixture.TestLayerId;
            var encodedTime = Uri.EscapeDataString("07/06/2024");

            var response = await _client.GetAsync(
                $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={encodedTime}&f=json");

            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);

            document.RootElement.TryGetProperty("features", out var featuresElement).Should().BeTrue();

            var objectIds = featuresElement.EnumerateArray()
                .Select(feature => TryReadObjectId(feature))
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToArray();

            objectIds.Should().Contain(4);
            objectIds.Should().NotContain(2);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeExtent_UnixTimestamps_ReturnsFeaturesBetween()
    {
        // Arrange
        var startDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var endDate = new DateTime(2024, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        var startTimestamp = ((DateTimeOffset)startDate).ToUnixTimeMilliseconds();
        var endTimestamp = ((DateTimeOffset)endDate).ToUnixTimeMilliseconds();

        var timeExtent = $"{startTimestamp},{endTimestamp}";
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={timeExtent}&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var result = JsonDocument.Parse(content);

        result.RootElement.TryGetProperty("features", out var featuresElement).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([1L, 2L, 4L]);

        // All returned features should be within the time range
        foreach (var feature in featuresElement.EnumerateArray())
        {
            feature.TryGetProperty("attributes", out var attributes).Should().BeTrue();

            // GSR f=json serializes esriFieldTypeDate attributes as epoch-millisecond
            // integers (UTC), so date fields arrive as JSON numbers, not strings. Check
            // whether any numeric field, interpreted as epoch-ms, falls within our range.
            var startMs = startTimestamp;
            var endMs = endTimestamp;
            var hasDateInRange = attributes.EnumerateObject().Any(property =>
                property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt64(out var epochMs)
                && epochMs >= startMs && epochMs <= endMs);

            hasDateInRange.Should().BeTrue($"Feature should have a datetime field within {startDate} to {endDate}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeExtent_ISO8601_ReturnsFeaturesBetween()
    {
        // Arrange
        var startDate = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var endDate = new DateTime(2024, 6, 30, 23, 59, 59, DateTimeKind.Utc);

        var startIso = startDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var endIso = endDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        var timeExtent = $"{startIso},{endIso}";
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act
        var encodedTime = Uri.EscapeDataString(timeExtent);
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={encodedTime}&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(content);

        result.RootElement.TryGetProperty("features", out _).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([2L, 4L]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeRelation_IntersectsDefault_AppliesCorrectTemporalLogic()
    {
        // Arrange
        var testDate = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var unixTimestamp = ((DateTimeOffset)testDate).ToUnixTimeMilliseconds();
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act - Test default timeRelation (should be esriTimeRelationIntersects)
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={unixTimestamp}&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(content);
        result.RootElement.TryGetProperty("features", out _).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([2L, 4L]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeRelation_ExplicitIntersects_AppliesCorrectTemporalLogic()
    {
        // Arrange
        var testDate = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var unixTimestamp = ((DateTimeOffset)testDate).ToUnixTimeMilliseconds();
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act - Test explicit esriTimeRelationIntersects
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={unixTimestamp}&timeRelation=esriTimeRelationIntersects&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(content);
        result.RootElement.TryGetProperty("features", out _).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([2L, 4L]);
    }

    public static IEnumerable<object[]> TimeRelationCases()
    {
        yield return new object[]
        {
            "2023-01-03T00:00:00Z",
            "esriTimeRelationIntersects",
            new long[] { 1, 4 }
        };

        yield return new object[]
        {
            "2023-01-10T00:00:00Z,2023-01-15T00:00:00Z",
            "esriTimeRelationContains",
            new long[] { 1, 2, 4 }
        };

        yield return new object[]
        {
            "2023-01-01T00:00:00Z,2024-02-01T00:00:00Z",
            "esriTimeRelationWithin",
            new long[] { 1, 3, 5 }
        };

        // esriTimeRelationOverlaps returns every feature overlapping the window with both ends
        // included (end >= queryStart AND start <= queryEnd), including features 2 and 4 that
        // span across the query window.
        yield return new object[]
        {
            "2023-12-15T00:00:00Z,2024-02-15T00:00:00Z",
            "esriTimeRelationOverlaps",
            new long[] { 1, 2, 3, 4 }
        };

        // Desktop GSR clients send start/end-relative esriTimeRelation
        // spellings. The feature interval is [timestamp, COALESCE(event_date, timestamp)];
        // a single query time sets queryStart == queryEnd.

        // start > queryStart (2023-01-04): OID 2,3,5.
        yield return new object[]
        {
            "2023-01-04T00:00:00Z",
            "esriTimeRelationAfterStartTime",
            new long[] { 2, 3, 5 }
        };

        // end < queryStart (2024-01-15): OID 1,3,5.
        yield return new object[]
        {
            "2024-01-15T00:00:00Z",
            "esriTimeRelationBeforeStartTime",
            new long[] { 1, 3, 5 }
        };

        // start > queryEnd (2023-01-10): OID 3,5.
        yield return new object[]
        {
            "2023-01-10T00:00:00Z",
            "esriTimeRelationAfterEndTime",
            new long[] { 3, 5 }
        };

        // end < queryEnd (2024-02-15): OID 1,3,5.
        yield return new object[]
        {
            "2024-02-15T00:00:00Z",
            "esriTimeRelationBeforeEndTime",
            new long[] { 1, 3, 5 }
        };
    }

    [Theory]
    [MemberData(nameof(TimeRelationCases))]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeRelation_UsesTimeInfoIntervals(
        string timeParam,
        string timeRelation,
        long[] expectedObjectIds)
    {
        // Arrange
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;
        var encodedTime = Uri.EscapeDataString(timeParam);

        // Act
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={encodedTime}&timeRelation={timeRelation}&f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);

        var objectIds = ExtractObjectIds(document);
        objectIds.Should().BeEquivalentTo(expectedObjectIds);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeRelation_OverlapsStartWithinEnd_IsAccepted()
    {
        // esriTimeRelationOverlapsStartWithinEnd is one of the six standard GSR
        // start/end-relative spellings; confirm it is accepted (not rejected with 400).
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;
        var encodedTime = Uri.EscapeDataString("2023-12-15T00:00:00Z,2024-02-15T00:00:00Z");

        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?" +
            $"time={encodedTime}&timeRelation=esriTimeRelationOverlapsStartWithinEnd&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        ExtractObjectIds(document).Should().BeEquivalentTo([1L, 2L, 3L, 4L]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TimeFilterAlias_IsAcceptedAndEquivalentToTime()
    {
        // The GSR API for Python (arcgis 2.4.x) serializes query(time_filter=) to the
        // "timeFilter" query parameter. It must be accepted as an alias of "time" rather
        // than rejected with HTTP 400 "Unknown query parameter: timeFilter".
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;
        var encodedTime = Uri.EscapeDataString("2023-12-15T00:00:00Z,2024-02-15T00:00:00Z");

        var timeFilterResponse = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?" +
            $"timeFilter={encodedTime}&timeRelation=esriTimeRelationOverlaps&f=json");

        timeFilterResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // The alias must produce the same result set as the canonical "time" parameter.
        var timeResponse = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?" +
            $"time={encodedTime}&timeRelation=esriTimeRelationOverlaps&f=json");
        timeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var timeFilterDocument = JsonDocument.Parse(await timeFilterResponse.Content.ReadAsStringAsync());
        using var timeDocument = JsonDocument.Parse(await timeResponse.Content.ReadAsStringAsync());

        ExtractObjectIds(timeFilterDocument).Should().BeEquivalentTo(ExtractObjectIds(timeDocument));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_CombinedTemporalAndSpatialFilter_ReturnsCorrectFeatures()
    {
        // Arrange
        var testDate = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var unixTimestamp = ((DateTimeOffset)testDate).ToUnixTimeMilliseconds();

        // 50 km around feature 2 includes time-excluded rows 1 (28 km) and 5 (37 km)
        // while excluding feature 4 (83 km); time keeps 2 and 4, so both together yield [2].
        var point = "{'x':-122.7,'y':37.7,'spatialReference':{'wkid':4326}}";
        var encodedGeometry = Uri.EscapeDataString(point);

        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act - Combine temporal and spatial filters
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?" +
            $"time={unixTimestamp}&" +
            $"geometry={encodedGeometry}&" +
            $"geometryType=esriGeometryPoint&" +
            $"spatialRel=esriSpatialRelIntersects&" +
            $"distance=50000&" +
            $"units=esriSRUnit_Meter&" +
            $"f=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(content);
        result.RootElement.TryGetProperty("features", out _).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([2L]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_BracketedTimeExtent_FeatureServer_MatchesPlainExtentAndExpectedFeatures()
        => await AssertBracketedTimeExtentMatchesPlainExtentAsync("FeatureServer");

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/query")]
    public async Task GeoServicesQuery_BracketedTimeExtent_MapServer_MatchesPlainExtentAndExpectedFeatures()
        => await AssertBracketedTimeExtentMatchesPlainExtentAsync("MapServer");

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_MalformedBracketedTimeExtent_ReturnsBadRequest()
    {
        var malformed = new[]
        {
            "[1672527600000, 1728950400000",
            "[1672527600000]",
            "[1672527600000, 1700000000000, 1728950400000]",
            "[1728950400000, 1672527600000]",
        };

        foreach (var encodedTime in malformed.Select(Uri.EscapeDataString))
        {
            var response = await _client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?time={encodedTime}&f=json");

            await response.AssertGeoServicesErrorAsync(400);
        }
    }

    private async Task AssertBracketedTimeExtentMatchesPlainExtentAsync(string serviceType)
    {
        var queryPath = $"/rest/services/{WebAppFixture.TestServiceId}/{serviceType}/{WebAppFixture.TestLayerId}/query";

        var response = await _client.GetAsync($"{queryPath}?where=1%3D1&outFields=%2A&f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        List<(long Id, DateTimeOffset Start, DateTimeOffset End)> features;
        using (var document = JsonDocument.Parse(content))
        {
            document.RootElement.TryGetProperty("features", out var featuresElement).Should().BeTrue(content);
            (document.RootElement.TryGetProperty("exceededTransferLimit", out var exceeded)
                && exceeded.ValueKind == JsonValueKind.True).Should().BeFalse("the unfiltered read must see every feature");

            features = featuresElement.EnumerateArray()
                .Select(feature =>
                {
                    var attributes = feature.GetProperty("attributes");
                    var start = TryReadTemporal(attributes, "timestamp");
                    return (Id: TryReadObjectId(feature), Start: start, End: TryReadTemporal(attributes, "event_date") ?? start);
                })
                .Where(feature => feature.Id.HasValue && feature.Start.HasValue)
                .Select(feature => (feature.Id!.Value, feature.Start!.Value, feature.End!.Value))
                .ToList();
        }

        var minStartMs = features.Min(feature => feature.Start).ToUnixTimeMilliseconds();
        var maxStartMs = features.Max(feature => feature.Start).ToUnixTimeMilliseconds();
        (maxStartMs - minStartMs).Should().BeGreaterThan(1, "the fixture needs distinct feature start times to prove selection");

        // Query from the earliest feature start to the midpoint, so the latest-starting feature is outside.
        var queryStartMs = minStartMs;
        var queryEndMs = minStartMs + ((maxStartMs - minStartMs) / 2);
        var queryStart = DateTimeOffset.FromUnixTimeMilliseconds(queryStartMs);
        var queryEnd = DateTimeOffset.FromUnixTimeMilliseconds(queryEndMs);

        var expectedClosed = features
            .Where(feature => feature.Start <= queryEnd && feature.End >= queryStart)
            .Select(feature => feature.Id)
            .ToList();
        var expectedOpenStart = features
            .Where(feature => feature.Start <= queryEnd)
            .Select(feature => feature.Id)
            .ToList();
        expectedClosed.Should().NotBeEmpty();
        expectedClosed.Count.Should().BeLessThan(features.Count, "the extent must exclude at least one feature");

        // The exact parameter set the GSR API for Python sent, including its '+'-encoded space.
        const string clientParameters =
            "where=1%3D1&outFields=%2A&returnGeometry=true&returnCountOnly=false&returnIdsOnly=false" +
            "&returnDistinctValues=false&returnExtentOnly=false&returnZ=false&returnM=false" +
            "&returnCentroid=false&returnAllRecords=true&returnTrueCurves=false&f=json";
        var cases = new (string Time, IReadOnlyCollection<long> Expected)[]
        {
            ($"%5B{queryStartMs}%2C+{queryEndMs}%5D", expectedClosed),
            ($"{queryStartMs},{queryEndMs}", expectedClosed),
            (Uri.EscapeDataString($"[null, {queryEndMs}]"), expectedOpenStart),
            ($"null,{queryEndMs}", expectedOpenStart),
        };

        foreach (var (time, expected) in cases)
        {
            var timeResponse = await _client.GetAsync($"{queryPath}?{clientParameters}&time={time}");
            timeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var timeContent = await timeResponse.Content.ReadAsStringAsync();
            using var timeDocument = JsonDocument.Parse(timeContent);
            timeDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse($"time={time} returned {timeContent}");

            ExtractObjectIds(timeDocument).Should().BeEquivalentTo(expected, $"time={time} on {serviceType}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_InvalidTimeFormat_ReturnsBadRequest()
    {
        // Arrange
        var invalidTimeFormats = new[]
        {
            "invalid-time",
            "not-a-timestamp",
            "2024-13-45T25:00:00Z", // Invalid date components
            "definitely-not-a-date"
        };

        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        foreach (var encodedTime in invalidTimeFormats.Select(Uri.EscapeDataString))
        {
            // Act
            var response = await _client.GetAsync(
                $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={encodedTime}&f=json");

            // Assert
            await response.AssertGeoServicesErrorAsync(400);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_InvalidTimeFormat_DoesNotLeakInputOrParserDetails()
    {
        const string sentinel = "LEAK_SENTINEL_TIME";
        var encodedTime = Uri.EscapeDataString($"not-a-time-{sentinel}");
        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={encodedTime}&f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Invalid time parameter.");
        content.Should().NotContain(sentinel);
        content.Should().NotContain("BytePositionInLine");
        content.Should().NotContain("LineNumber");
        content.Should().NotContain("System.Text.Json");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TemporalFieldNotFound_ReturnsError()
    {
        // Arrange - Use a service/layer that doesn't have temporal fields
        var testDate = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var unixTimestamp = ((DateTimeOffset)testDate).ToUnixTimeMilliseconds();
        var serviceId = "non-temporal-service";
        var layerId = 0;

        // Act
        var response = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?time={unixTimestamp}&f=json");

        // Assert
        // Non-existent service returns a GeoServices 404 error envelope (HTTP 200).
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TemporalFilterViaPost_ReturnsCorrectFeatures()
    {
        // Arrange
        var testDate = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var unixTimestamp = ((DateTimeOffset)testDate).ToUnixTimeMilliseconds();

        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        using var formData = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("time", unixTimestamp.ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("timeRelation", "esriTimeRelationIntersects")
        });

        // Act
        var response = await _client.PostAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query",
            formData);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(content);
        result.RootElement.TryGetProperty("features", out _).Should().BeTrue();
        ExtractObjectIds(result).Should().BeEquivalentTo([2L, 4L]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoServicesQuery_TemporalFilterWithPagination_ReturnsPagedResults()
    {
        // Arrange
        var startDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var endDate = new DateTime(2024, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        var startTimestamp = ((DateTimeOffset)startDate).ToUnixTimeMilliseconds();
        var endTimestamp = ((DateTimeOffset)endDate).ToUnixTimeMilliseconds();
        var timeExtent = $"{startTimestamp},{endTimestamp}";

        var serviceId = WebAppFixture.TestServiceId;
        var layerId = WebAppFixture.TestLayerId;

        // Act
        var firstPageResponse = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?" +
            $"time={timeExtent}&" +
            $"orderByFields=objectid%20ASC&" +
            $"resultOffset=0&" +
            $"resultRecordCount=2&" +
            $"f=json");

        firstPageResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var firstPage = JsonDocument.Parse(await firstPageResponse.Content.ReadAsStringAsync());
        ExtractObjectIds(firstPage).Should().Equal(1L, 2L);

        var secondPageResponse = await _client.GetAsync(
            $"/rest/services/{serviceId}/FeatureServer/{layerId}/query?" +
            $"time={timeExtent}&" +
            $"orderByFields=objectid%20ASC&" +
            $"resultOffset=2&" +
            $"resultRecordCount=2&" +
            $"f=json");

        secondPageResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var secondPage = JsonDocument.Parse(await secondPageResponse.Content.ReadAsStringAsync());
        ExtractObjectIds(secondPage).Should().Equal(4L);
    }

    private static List<long> ExtractObjectIds(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("features", out var featuresElement))
        {
            return [];
        }

        var ids = new List<long>();
        ids.AddRange(featuresElement.EnumerateArray()
            .Select(feature =>
                feature.TryGetProperty("attributes", out var attributes) &&
                attributes.TryGetProperty("objectid", out var objectId) &&
                objectId.ValueKind == JsonValueKind.Number &&
                objectId.TryGetInt64(out var idValue)
                    ? (long?)idValue
                    : null)
            .Where(id => id.HasValue)
            .Select(id => id.GetValueOrDefault()));

        return ids;
    }
}
