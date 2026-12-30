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
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Performance;
using Honua.TestKit.Security;
using Xunit.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Comprehensive;

[Collection("Database")]
[Protocol(TestProtocols.Comprehensive)]
public class ApiSurfaceComplianceTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private readonly ITestOutputHelper _output;
    private string _schema = string.Empty;

    public ApiSurfaceComplianceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _schema = await _fixture.CreateIsolatedSchemaAsync(nameof(ApiSurfaceComplianceTests));
        await ServerTestData.SeedAsync(_fixture.Postgres, _schema);
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.HealthCheck)]
    [Endpoint("GET /healthz/live")]
    [Endpoint("GET /healthz/ready")]
    [Endpoint("GET /healthz/metrics")]
    [Endpoint("GET /metrics")]
    public async Task HealthEndpoints_AllVariations_ReturnCorrectStatus()
    {
        using var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", "test-admin-password");

        var endpoints = new[] { "/healthz/live", "/healthz/ready", "/healthz/metrics", "/metrics" };

        foreach (var endpoint in endpoints)
        {
            var (response, duration) = await PerformanceAssertions.MeasureAsync(
                () => client.GetAsync(endpoint));

            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var content = await response.Content.ReadAsStringAsync();
            content.Should().NotBeEmpty();

            _output.WriteLine($"Health endpoint {endpoint}: {response.StatusCode} ({duration.TotalMilliseconds:F1}ms)");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task FeatureServerMetadata_AllLayers_ReturnValidJson()
    {
        using var client = _fixture.CreateClient(_schema);

        // Test service metadata
        var serviceResponse = await client.GetAsync("/rest/services/test/FeatureServer?f=json");
        serviceResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var serviceContent = await serviceResponse.Content.ReadAsStringAsync();
        serviceContent.Should().Contain("\"layers\"");
        serviceContent.Should().Contain("\"spatialReference\"");

        // Test layer metadata for layer 0
        var layerResponse = await client.GetAsync("/rest/services/test/FeatureServer/0?f=json");
        layerResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var layerContent = await layerResponse.Content.ReadAsStringAsync();
        layerContent.Should().Contain("\"name\"");
        layerContent.Should().Contain("\"geometryType\"");
        layerContent.Should().Contain("\"fields\"");

        // Test invalid layer ID (GeoServices 200 + {"error":{"code":404}})
        var invalidResponse = await client.GetAsync("/rest/services/test/FeatureServer/999?f=json");
        await invalidResponse.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/features")]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task OgcApiFeatures_LandingPageAndConformance_ReturnValidResponses()
    {
        using var client = _fixture.CreateClient(_schema);

        // Test landing page
        var landingResponse = await client.GetAsync("/ogc/features");
        landingResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var landingContent = await landingResponse.Content.ReadAsStringAsync();
        landingContent.Should().Contain("\"links\"");
        landingContent.Should().Contain("\"title\"");

        // Test conformance
        var conformanceResponse = await client.GetAsync("/ogc/features/conformance");
        conformanceResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var conformanceContent = await conformanceResponse.Content.ReadAsStringAsync();
        conformanceContent.Should().Contain("\"conformsTo\"");
        conformanceContent.Should().Contain("http://www.opengis.net/spec/ogcapi-features-1");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task QueryEndpoints_VariousParameters_ReturnValidResults()
    {
        using var client = _fixture.CreateClient(_schema);

        var testCases = new (string Endpoint, int ExpectedCount, long[]? ExpectedIds, string Description)[]
        {
            ("/rest/services/test/FeatureServer/0/query?f=json&where=1=1", 5, [1, 2, 3, 4, 5], "FeatureServer basic query"),
            ("/rest/services/test/FeatureServer/0/query?f=geojson&where=1=1", 5, [1, 2, 3, 4, 5], "FeatureServer GeoJSON"),
            ("/rest/services/test/FeatureServer/0/query?f=json&where=1=1&resultRecordCount=2", 2, null, "FeatureServer with limit"),
            ("/rest/services/test/FeatureServer/0/query?f=json&objectIds=1,2,3", 3, [1, 2, 3], "FeatureServer with object IDs"),
            ("/ogc/features/collections/0/items", 5, [1, 2, 3, 4, 5], "OGC basic query"),
            ("/ogc/features/collections/0/items?limit=2", 2, null, "OGC with limit"),
            ("/ogc/features/collections/0/items?f=json", 5, [1, 2, 3, 4, 5], "OGC JSON format"),
            ("/ogc/features/collections/0/items?bbox=-122.8,37.4,-122.2,37.9", 4, [1, 2, 3, 5], "OGC with matching bbox"),
            ("/ogc/features/collections/0/items?bbox=0,0,1,1", 1, [3], "OGC with non-matching bbox"),
        };

        foreach (var (endpoint, expectedCount, expectedIds, description) in testCases)
        {
            var (ids, duration) = await QueryFeatureIdsAsync(client, endpoint);
            ids.Should().HaveCount(expectedCount, description);
            if (expectedIds is not null)
            {
                ids.Should().BeEquivalentTo(expectedIds, description);
            }

            _output.WriteLine($"{description}: {ids.Length} features ({duration.TotalMilliseconds:F1}ms)");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task ErrorHandling_InvalidParameters_ReturnAppropriateStatusCodes()
    {
        using var client = _fixture.CreateClient(_schema);

        var errorTestCases = new[]
        {
            // Invalid service/collection
            ("/rest/services/invalid/FeatureServer", HttpStatusCode.NotFound, "Invalid service ID"),
            ("/ogc/features/collections/invalid/items", HttpStatusCode.NotFound, "Invalid collection ID"),

            // Invalid layer ID
            ("/rest/services/test/FeatureServer/999", HttpStatusCode.NotFound, "Invalid layer ID"),
            ("/rest/services/test/FeatureServer/abc", HttpStatusCode.NotFound, "Non-numeric layer ID"),

            // Invalid query parameters
            ("/rest/services/test/FeatureServer/0/query?where=invalid sql syntax", HttpStatusCode.BadRequest, "Invalid SQL where clause"),
            ("/ogc/features/collections/0/items?bbox=invalid", HttpStatusCode.BadRequest, "Invalid bbox format"),
            ("/ogc/features/collections/0/items?limit=-1", HttpStatusCode.BadRequest, "Negative limit"),
            // OGC API - Features Part 1 /req/core/fc-limit-definition (d): an over-maximum
            // limit is clamped to the server maximum, not rejected with a 400.
            ("/ogc/features/collections/0/items?limit=999999", HttpStatusCode.OK, "Limit too large (clamped)"),
        };

        foreach (var (endpoint, expectedStatus, description) in errorTestCases)
        {
            var response = await client.GetAsync(endpoint);

            // GeoServices (/rest/services) error responses use the GSR contract:
            // HTTP 200 + {"error":{"code":N}}. OGC API endpoints
            // keep RFC 7807 HTTP status semantics.
            if (endpoint.StartsWith("/rest/services", StringComparison.Ordinal) && (int)expectedStatus >= 400)
            {
                await response.AssertGeoServicesErrorAsync((int)expectedStatus);
            }
            else
            {
                response.StatusCode.Should().Be(expectedStatus, description);
            }

            _output.WriteLine($"{description}: {response.StatusCode} (expected {expectedStatus})");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContentNegotiation)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task ContentNegotiation_VariousFormats_ReturnCorrectContentType()
    {
        using var client = _fixture.CreateClient(_schema);

        var contentTests = new[]
        {
            // FeatureServer formats
            ("/rest/services/test/FeatureServer/0/query?f=json&where=1=1", "application/json", "FeatureServer JSON"),
            ("/rest/services/test/FeatureServer/0/query?f=geojson&where=1=1", "application/geo+json", "FeatureServer GeoJSON"),

            // OGC API formats via parameter
            ("/ogc/features/collections/0/items?f=json", "application/json", "OGC JSON via parameter"),
            ("/ogc/features/collections/0/items", "application/geo+json", "OGC default GeoJSON"),
        };

        foreach (var (endpoint, expectedContentType, description) in contentTests)
        {
            var response = await client.GetAsync(endpoint);
            response.StatusCode.Should().Be(HttpStatusCode.OK, description);

            var actualContentType = response.Content.Headers.ContentType?.MediaType
                ?? throw new InvalidOperationException($"Expected a content type for {description}.");
            actualContentType.Should().StartWith(expectedContentType, description);

            _output.WriteLine($"{description}: {actualContentType} (expected {expectedContentType})");
        }
    }

    [IntegrationTest]
    [Operation(Operations.SpatialQuery)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task SpatialQueries_VariousGeometries_ReturnFilteredResults()
    {
        using var client = _fixture.CreateClient(_schema);

        var spatialTests = new (string Endpoint, long[] ExpectedIds, string Description)[]
        {
            ("/rest/services/test/FeatureServer/0/query?f=json&geometry=-122.8,37.4,-122.2,37.9&geometryType=esriGeometryEnvelope&inSR=4326",
                [1, 2, 5], "FeatureServer matching bbox"),
            ("/rest/services/test/FeatureServer/0/query?f=json&geometry=-1,-1,1,1&geometryType=esriGeometryEnvelope&inSR=4326",
                [], "FeatureServer non-matching bbox"),
            ("/rest/services/test/FeatureServer/0/query?f=json&geometry=-122.5,37.5&geometryType=esriGeometryPoint&inSR=4326&distance=1000&units=esriSRUnit_Meter",
                [1], "FeatureServer matching distance"),
            ("/rest/services/test/FeatureServer/0/query?f=json&geometry=0,0&geometryType=esriGeometryPoint&inSR=4326&distance=1000&units=esriSRUnit_Meter",
                [], "FeatureServer non-matching distance"),
            ("/ogc/features/collections/0/items?bbox=-122.8,37.4,-122.2,37.9",
                [1, 2, 3, 5], "OGC matching bbox"),
            ("/ogc/features/collections/0/items?bbox=-1,-1,1,1",
                [3], "OGC non-matching bbox"),
        };

        foreach (var (endpoint, expectedIds, description) in spatialTests)
        {
            var (ids, duration) = await QueryFeatureIdsAsync(client, endpoint);
            duration.Should().BeLessThanOrEqualTo(PerformanceAssertions.Thresholds.LargeSpatialQuery);
            ids.Should().BeEquivalentTo(expectedIds, description);
            _output.WriteLine($"{description}: {ids.Length} features ({duration.TotalMilliseconds:F1}ms)");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task SecurityMeasures_CommonAttacks_AreBlocked()
    {
        using var client = _fixture.CreateClient(_schema);

        var sqlInjectionResult = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        sqlInjectionResult.AllSafe.Should().BeTrue("SQL injection attempts should be blocked");
        sqlInjectionResult.AllRejectedAsBadRequest.Should().BeTrue("each payload must be refused as invalid input");
        sqlInjectionResult.Attempts.Should().NotContain(
            a => a.ResponseContent.Contains("Unknown query parameter", StringComparison.OrdinalIgnoreCase),
            "SQL injection payloads must target the allowed where parameter");
        _output.WriteLine($"SQL Injection Test: {sqlInjectionResult.SafetyScore:P1} safety score");

        // Test XSS resistance
        var xssResult = await SecurityTestScenarios.TestXssVulnerability(
            client, "/ogc/features/collections/0/items", "filter");

        xssResult.AllSafe.Should().BeTrue("XSS attempts should be sanitized");
        _output.WriteLine($"XSS Test: {xssResult.SafetyScore:P1} safety score");

    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /odata/Features")]
    public async Task CorsConfiguration_MaliciousOrigins_AreNotAllowedOrReflected()
    {
        using var client = _fixture.CreateClient(_schema);
        var endpoints = new[]
        {
            "/ogc/features/collections/0/items",
            "/rest/services/test/FeatureServer/0/query",
            "/odata/Features"
        };

        foreach (var endpoint in endpoints)
        {
            var result = await SecurityTestScenarios.TestCorsConfiguration(client, endpoint);
            foreach (var vulnerable in result.Attempts.Where(a => !a.IsSafe))
            {
                _output.WriteLine($"CORS vulnerability on {endpoint} for '{vulnerable.Payload}': {vulnerable.ResponseContent}");
            }

            result.AllSafe.Should().BeTrue($"malicious origins must not be reflected or wildcarded on {endpoint}");
            _output.WriteLine($"CORS Test {endpoint}: {result.SafetyScore:P1} safety score");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task Pagination_VariousPageSizes_WorksCorrectly()
    {
        using var client = _fixture.CreateClient(_schema);

        var featureServerPages = new[]
        {
            "/rest/services/test/FeatureServer/0/query?f=json&where=1=1&orderByFields=objectid%20ASC&resultRecordCount=2&resultOffset=0",
            "/rest/services/test/FeatureServer/0/query?f=json&where=1=1&orderByFields=objectid%20ASC&resultRecordCount=2&resultOffset=2",
            "/rest/services/test/FeatureServer/0/query?f=json&where=1=1&orderByFields=objectid%20ASC&resultRecordCount=2&resultOffset=4",
        };
        await AssertDisjointPagesAsync(client, featureServerPages, [2, 2, 1]);

        var ogcPages = new[]
        {
            "/ogc/features/collections/0/items?limit=2&offset=0",
            "/ogc/features/collections/0/items?limit=2&offset=2",
            "/ogc/features/collections/0/items?limit=2&offset=4",
        };
        await AssertDisjointPagesAsync(client, ogcPages, [2, 2, 1]);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /openapi.json")]
    public async Task OpenApiSpec_Endpoint_ReturnsValidSpecification()
    {
        using var client = _fixture.CreateClient(_schema);

        var response = await client.GetAsync("/openapi.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("\"openapi\"");
        content.Should().Contain("\"paths\"");
        content.Should().Contain("\"components\"");

        _output.WriteLine($"OpenAPI spec length: {content.Length} characters");
    }

    [IntegrationTest]
    [Trait("Category", "Performance")]
    [Operation(Operations.Performance)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PerformanceBenchmark_CriticalEndpoints_MeetThresholds()
    {
        using var client = _fixture.CreateClient(_schema);

        var benchmarkEndpoints = new[]
        {
            ("/healthz/live", PerformanceAssertions.Thresholds.MetadataQuery, "Health check"),
            ("/rest/services/test/FeatureServer", PerformanceAssertions.Thresholds.MetadataQuery, "Service metadata"),
            ("/rest/services/test/FeatureServer/0/query?f=json&where=1=1&resultRecordCount=10", PerformanceAssertions.Thresholds.SmallFeatureQuery, "Small query"),
            ("/ogc/features/collections/0/items?limit=10", PerformanceAssertions.Thresholds.SmallFeatureQuery, "OGC small query"),
        };

        foreach (var (endpoint, threshold, description) in benchmarkEndpoints)
        {
            var result = await PerformanceAssertions.BenchmarkAsync(
                () => client.GetAsync(endpoint),
                iterations: 20,
                operationName: description);

            result.ShouldMeetCriteria(threshold, threshold * 2, minSuccessRate: 0.9);

            _output.WriteLine(result.ToString());
        }
    }

    private async Task AssertDisjointPagesAsync(HttpClient client, string[] pageEndpoints, int[] expectedCounts)
    {
        var seenIds = new HashSet<long>();
        for (int i = 0; i < pageEndpoints.Length; i++)
        {
            var (ids, _) = await QueryFeatureIdsAsync(client, pageEndpoints[i]);
            ids.Should().HaveCount(expectedCounts[i], $"page {i + 1} for {pageEndpoints[i]}");
            ids.Should().OnlyContain(id => seenIds.Add(id), $"page {i + 1} must not repeat earlier feature IDs");
            _output.WriteLine($"Page {i + 1} ({pageEndpoints[i]}): [{string.Join(", ", ids)}]");
        }

        seenIds.Should().BeEquivalentTo(new long[] { 1, 2, 3, 4, 5 });
    }

    private static async Task<(long[] Ids, TimeSpan Duration)> QueryFeatureIdsAsync(HttpClient client, string endpoint)
    {
        var (response, duration) = await PerformanceAssertions.MeasureAsync(() => client.GetAsync(endpoint));
        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{endpoint} should succeed");
            var content = await response.Content.ReadAsStringAsync();
            content.Should().NotBeEmpty($"{endpoint} should return content");
            using var doc = JsonDocument.Parse(content);
            return (ExtractFeatureIds(doc.RootElement), duration);
        }
    }

    private static long[] ExtractFeatureIds(JsonElement root)
    {
        root.TryGetProperty("error", out _).Should().BeFalse("response must not contain a protocol error envelope");
        root.TryGetProperty("features", out var features).Should().BeTrue("response must contain a features array");
        features.ValueKind.Should().Be(JsonValueKind.Array);
        return features.EnumerateArray().Select(ReadFeatureId).ToArray();
    }

    private static long ReadFeatureId(JsonElement feature)
    {
        if (feature.TryGetProperty("id", out var id))
        {
            return id.ValueKind == JsonValueKind.Number
                ? id.GetInt64()
                : long.Parse(id.GetString()!, CultureInfo.InvariantCulture);
        }

        if (feature.TryGetProperty("attributes", out var attrs)
            && TryReadObjectId(attrs) is long attrId)
        {
            return attrId;
        }

        if (feature.TryGetProperty("properties", out var props)
            && TryReadObjectId(props) is long propId)
        {
            return propId;
        }

        throw new InvalidOperationException($"Feature missing id/objectid: {feature}");
    }

    private static long? TryReadObjectId(JsonElement container)
    {
        foreach (var property in container.EnumerateObject())
        {
            if (property.Name.Equals("objectid", StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.GetInt64();
            }
        }

        return null;
    }
}
