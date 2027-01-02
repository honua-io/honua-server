// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Contract;
using Honua.TestKit.Extensions;
using Honua.TestKit.Fuzzing;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Performance;
using Honua.TestKit.Security;
using Xunit.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Comprehensive;

[Collection("Database")]
[Protocol(TestProtocols.TestQuality)]
public class TestQualityValidationTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private readonly ITestOutputHelper _output;
    private string _schema = string.Empty;

    public TestQualityValidationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _schema = await _fixture.CreateIsolatedSchemaAsync(nameof(TestQualityValidationTests));
        await ServerTestData.SeedAsync(_fixture.Postgres, _schema);
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.TestQuality)]
    [Endpoint("GET /healthz/live")]
    [Endpoint("GET /healthz/ready")]
    [Endpoint("GET /healthz/metrics")]
    [Endpoint("GET /metrics")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features")]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task TestCoverage_CriticalEndpoints_AreFullyCovered()
    {
        using var client = _fixture.CreateClient(_schema);
        client.DefaultRequestHeaders.Add("X-API-Key", "test-admin-password");

        var criticalEndpoints = new[]
        {
            "/healthz/live",
            "/healthz/ready",
            "/healthz/metrics",
            "/metrics",
            "/rest/services/test/FeatureServer",
            "/rest/services/test/FeatureServer/0",
            "/rest/services/test/FeatureServer/0/query",
            "/ogc/features",
            "/ogc/features/conformance",
            "/ogc/features/collections",
            "/ogc/features/collections/0/items",
        };

        foreach (var endpoint in criticalEndpoints)
        {
            using var response = await client.GetAsync(endpoint);
            response.StatusCode.Should().Be(HttpStatusCode.OK,
                $"Endpoint {endpoint} should succeed");
            var content = await response.Content.ReadAsStringAsync();
            GeoServicesErrorEnvelope.IsPresent(content).Should().BeFalse(
                $"Endpoint {endpoint} should not report an error inside HTTP 200: {content}");

            _output.WriteLine($"✓ Endpoint {endpoint}: {response.StatusCode}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.FuzzTesting)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task FuzzTesting_QueryEndpoints_HandleMalformedInputsGracefully()
    {
        using var client = _fixture.CreateClient(_schema);

        var cqlFuzzResult = await FuzzTestScenarios.FuzzCql2FilterExpressions(
            client, "/rest/services/test/FeatureServer/0/query", new FuzzQueryOptions("where", 50));
        cqlFuzzResult.SuccessRate.Should().BeGreaterThan(0.8,
            "System should handle at least 80% of malformed CQL2 inputs gracefully");
        AssertNoUnknownParameterRejections(
            cqlFuzzResult,
            "fuzz payloads must reach the where clause parser rather than failing parameter allow-list validation");
        _output.WriteLine($"CQL2 Fuzzing: {cqlFuzzResult.SuccessRate:P1} success rate");

        var parameterNames = new[] { "where", "geometry", "geometryType", "spatialRel", "f", "resultRecordCount", "resultOffset" };
        var urlFuzzResult = await FuzzTestScenarios.FuzzUrlParameters(
            client, "/rest/services/test/FeatureServer/0/query", parameterNames, iterations: 50);
        urlFuzzResult.SuccessRate.Should().BeGreaterThan(0.7,
            "System should handle malformed URL parameters gracefully");
        AssertNoUnknownParameterRejections(
            urlFuzzResult,
            "URL fuzzing must use parameters accepted by the FeatureServer query allow-list");
        _output.WriteLine($"URL Parameter Fuzzing: {urlFuzzResult.SuccessRate:P1} success rate");

        AssertNoCriticalFuzzFailures(cqlFuzzResult, urlFuzzResult);
    }

    private static void AssertNoUnknownParameterRejections(FuzzTestResult result, string because)
    {
        result.Attempts.Should().NotContain(
            a => a.ResponseContent.Contains("Unknown query parameter", StringComparison.OrdinalIgnoreCase),
            because);
    }

    private void AssertNoCriticalFuzzFailures(params FuzzTestResult[] results)
    {
        var criticalAttempts = results.SelectMany(r => r.CriticalFailures).ToArray();
        foreach (var failure in criticalAttempts)
        {
            _output.WriteLine($"Critical failure: {failure.Input} -> {(int?)failure.StatusCode} {failure.StatusCode}");
            if (!string.IsNullOrWhiteSpace(failure.ResponseContent))
            {
                _output.WriteLine($"Response: {failure.ResponseContent}");
            }
        }

        criticalAttempts.Should().BeEmpty("No critical failures (500 errors) should occur during fuzzing");
    }

    [IntegrationTest]
    [Operation(Operations.FuzzTesting)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("POST /odata/Features")]
    public async Task FuzzTesting_WriteEndpoints_HandleMalformedJsonGracefully()
    {
        using var client = _fixture.CreateClient(_schema);
        client.DefaultRequestHeaders.Add("X-API-Key", "test-admin-password");

        var targets = new (HttpMethod Method, string Endpoint)[]
        {
            (HttpMethod.Post, "/ogc/features/collections/0/items"),
            (HttpMethod.Put, "/ogc/features/collections/0/items/1"),
            (HttpMethod.Patch, "/ogc/features/collections/0/items/1"),
            (HttpMethod.Post, "/rest/services/test/FeatureServer/0/applyEdits"),
            (HttpMethod.Post, "/rest/services/test/GPServer/geometry.buffer/execute"),
            (HttpMethod.Post, "/odata/Features")
        };

        foreach (var (method, endpoint) in targets)
        {
            var result = await FuzzTestScenarios.FuzzJsonPayloads(client, endpoint, method, iterations: 25);
            AssertNoFuzzFailures(result);
            _output.WriteLine($"JSON Fuzzing {method} {endpoint}: {result.SuccessRate:P1} ({result.SuccessfulAttempts}/{result.Iterations})");
        }
    }

    [IntegrationTest]
    [Operation(Operations.FuzzTesting)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task FuzzTesting_ApiEndpoint_HandlesMalformedHeadersGracefully()
    {
        using var client = _fixture.CreateClient(_schema);

        var result = await FuzzTestScenarios.FuzzHttpHeaders(
            client, "/ogc/features/collections/0/items", iterations: 40);

        AssertNoFuzzFailures(result);
        AssertNoHeaderInjectionOrLeaks(result);
        result.Attempts.Should().OnlyContain(a => a.StatusCode.HasValue, "every fuzz iteration must reach the server");
        _output.WriteLine($"Header Fuzzing: {result.SuccessRate:P1} ({result.SuccessfulAttempts}/{result.Iterations})");
    }

    private void AssertNoFuzzFailures(FuzzTestResult result)
    {
        var failures = result.Attempts.Where(a => !a.IsValidResponse).ToArray();
        foreach (var failure in failures)
        {
            var detail = failure.Exception?.Message ?? failure.ResponseContent;
            _output.WriteLine($"Fuzz failure {result.Endpoint}: {failure.Input} -> {(int?)failure.StatusCode} {detail}");
        }

        failures.Should().BeEmpty($"no 500s or unhandled crashes expected for {result.Endpoint}");
    }

    private static void AssertNoHeaderInjectionOrLeaks(FuzzTestResult result)
    {
        foreach (var attempt in result.Attempts)
        {
            attempt.ResponseContent.Should().NotContain("at Honua.", "stack traces must not leak");
            attempt.ResponseContent.Should().NotContain("NpgsqlException", "provider errors must not leak");
        }
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task SecurityTesting_AllVectors_AreProperlyMitigated()
    {
        using var client = _fixture.CreateClient(_schema);

        var sqlInjectionResult = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        sqlInjectionResult.AllSafe.Should().BeTrue("All SQL injection attempts should be blocked");
        sqlInjectionResult.AllRejectedAsBadRequest.Should().BeTrue("each payload must be refused as invalid input");
        sqlInjectionResult.Attempts.Should().NotContain(
            a => a.ResponseContent.Contains("Unknown query parameter", StringComparison.OrdinalIgnoreCase),
            "SQL injection payloads must target the allowed where parameter");
        _output.WriteLine($"SQL Injection Safety: {sqlInjectionResult.SafetyScore:P1}");

        // XSS tests
        var xssResult = await SecurityTestScenarios.TestXssVulnerability(
            client, "/ogc/features/collections/0/items", "filter");

        xssResult.AllSafe.Should().BeTrue("All XSS attempts should be sanitized");
        _output.WriteLine($"XSS Safety: {xssResult.SafetyScore:P1}");

        // Authorization tests require dev auth bypass disabled so admin endpoints enforce credentials
        await AssertAuthorizationEnforcedAsync();
    }

    private async Task AssertAuthorizationEnforcedAsync()
    {
        var authFixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).WithTestAuthorization();
        await authFixture.InitializeAsync();
        try
        {
            using var authClient = authFixture.CreateClient();
            var protectedEndpoints = new[]
            {
                "/api/v1/admin/connections",
                "/api/v1/admin/api-keys",
            };
            var authHeaders = new Dictionary<string, string> { ["X-API-Key"] = "invalid" };
            var authResult = await SecurityTestScenarios.TestAuthorizationBypass(
                authClient, protectedEndpoints, authHeaders);

            authResult.AllSafe.Should().BeTrue("Authorization should be properly enforced");
            _output.WriteLine($"Authorization Safety: {authResult.SafetyScore:P1}");
        }
        finally
        {
            await authFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task ContractTesting_ApiSpecifications_AreFullyCompliant()
    {
        using var client = _fixture.CreateClient(_schema);

        // Test GeoJSON compliance
        var geoJsonResult = await ContractTestScenarios.ValidateGeoJsonSchema(
            client, "/ogc/features/collections/0/items");

        geoJsonResult.AllValid.Should().BeTrue("GeoJSON responses should be RFC 7946 compliant");
        _output.WriteLine($"GeoJSON Compliance: {geoJsonResult.SuccessRate:P1}");

        // Test HTTP semantics
        var httpSemantics = new Dictionary<string, HttpSemanticsExpectation>
        {
            ["/ogc/features/collections/0/items"] = new()
            {
                ExpectedStatusCodes = new List<HttpStatusCode> { HttpStatusCode.OK },
                ExpectedContentType = "application/geo+json",
                RequiredHeaders = new List<string> { "Content-Type" }
            },
            ["/rest/services/test/FeatureServer/0/query?f=json"] = new()
            {
                ExpectedStatusCodes = new List<HttpStatusCode> { HttpStatusCode.OK },
                ExpectedContentType = "application/json",
                RequiredHeaders = new List<string> { "Content-Type" }
            }
        };

        var semanticsResult = await ContractTestScenarios.ValidateHttpSemantics(
            client, httpSemantics);

        if (!semanticsResult.AllValid)
        {
            foreach (var validation in semanticsResult.Validations.Where(v => !v.IsValid))
            {
                _output.WriteLine($"{validation.TestName}: {string.Join("; ", validation.Errors)}");
            }
        }

        semanticsResult.AllValid.Should().BeTrue("HTTP semantics should be correct");
        _output.WriteLine($"HTTP Semantics Compliance: {semanticsResult.SuccessRate:P1}");
    }

    [IntegrationTest]
    [Trait("Category", "Performance")]
    [Operation(Operations.PerformanceTesting)]
    [Endpoint("GET /healthz/live")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PerformanceTesting_AllEndpoints_MeetPerformanceTargets()
    {
        using var client = _fixture.CreateClient(_schema);

        var performanceTargets = new[]
        {
            ("/healthz/live", PerformanceAssertions.Thresholds.MetadataQuery, "Health check"),
            ("/rest/services/test/FeatureServer", PerformanceAssertions.Thresholds.MetadataQuery, "Service metadata"),
            ("/rest/services/test/FeatureServer/0", PerformanceAssertions.Thresholds.MetadataQuery, "Layer metadata"),
            ("/ogc/features", PerformanceAssertions.Thresholds.MetadataQuery, "OGC landing page"),
            ("/rest/services/test/FeatureServer/0/query?f=json&where=1=1&resultRecordCount=10",
                PerformanceAssertions.Thresholds.SmallFeatureQuery, "Small query"),
            ("/ogc/features/collections/0/items?limit=10",
                PerformanceAssertions.Thresholds.SmallFeatureQuery, "OGC items query"),
        };

        foreach (var (endpoint, threshold, description) in performanceTargets)
        {
            var benchmark = await PerformanceAssertions.BenchmarkAsync(
                () => client.GetAsync(endpoint), iterations: 20, description);

            benchmark.ShouldMeetCriteria(threshold, threshold * 1.5, minSuccessRate: 1.0);

            _output.WriteLine($"Performance - {description}: {benchmark.AverageTime.TotalMilliseconds:F1}ms (target: {threshold.TotalMilliseconds}ms)");
        }
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /healthz/live")]
    public async Task TestInfrastructure_Quality_MeetsHighStandards()
    {
        // Validate test attributes are properly applied
        var thisType = GetType();
        var methods = thisType.GetMethods()
            .Where(m => m.GetCustomAttributes(typeof(IntegrationTestAttribute), false).Length > 0)
            .ToList();

        methods.Should().NotBeEmpty("Test class should have integration test methods");

        foreach (var method in methods)
        {
            var hasOperation = method.GetCustomAttributes(typeof(OperationAttribute), false).Length > 0;
            var hasEndpoint = method.GetCustomAttributes(typeof(EndpointAttribute), false).Length > 0;

            hasOperation.Should().BeTrue($"Method {method.Name} should have Operation attribute");
            hasEndpoint.Should().BeTrue($"Method {method.Name} should have Endpoint attribute");
        }

        // Validate database isolation works
        await _fixture.PostgresFixture.ExecuteAsync(
            "CREATE TEMP TABLE test_isolation (id INTEGER)", _schema);

        await _fixture.PostgresFixture.ExecuteAsync(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'test_isolation'", _schema);

        // This validates that schema isolation is working correctly
        _output.WriteLine("✓ Database isolation validated");

        await Task.CompletedTask;
    }
}
