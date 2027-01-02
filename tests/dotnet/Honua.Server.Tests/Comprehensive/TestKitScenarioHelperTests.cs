// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Contract;
using Honua.TestKit.Fuzzing;
using Honua.TestKit.Performance;
using Honua.TestKit.Security;

namespace Honua.Server.Tests.Comprehensive;

[Protocol(TestProtocols.TestQuality)]
public sealed class TestKitScenarioHelperTests
{
    [UnitTest]
    public async Task ValidateGeoJsonSchema_PointWithOutOfRangeCoordinates_ReportsInvalid()
    {
        const string payload =
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[200.0,95.0]},"properties":{}}]}""";
        using var client = CreateStubClient(HttpStatusCode.OK, payload);

        var result = await ContractTestScenarios.ValidateGeoJsonSchema(client, "/ogc/features/collections/0/items");

        result.AllValid.Should().BeFalse();
        result.Validations.Single().Errors.Should().Contain(
            error => error.Contains("Invalid coordinates", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task ValidateGeoJsonSchema_ValidPolygon_ReturnsValid()
    {
        const string payload =
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[-122.5,37.5],[-122.4,37.5],[-122.4,37.6],[-122.5,37.5]]]},"properties":{}}]}""";
        using var client = CreateStubClient(HttpStatusCode.OK, payload);

        var result = await ContractTestScenarios.ValidateGeoJsonSchema(client, "/ogc/features/collections/0/items");

        result.AllValid.Should().BeTrue();
    }

    [UnitTest]
    public async Task ValidateGeoJsonSchema_PolygonWithOutOfRangeCoordinates_ReportsCoordinateError()
    {
        const string payload =
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[200.0,37.5],[-122.4,37.5],[-122.4,37.6],[200.0,37.5]]]},"properties":{}}]}""";
        using var client = CreateStubClient(HttpStatusCode.OK, payload);

        var result = await ContractTestScenarios.ValidateGeoJsonSchema(client, "/ogc/features/collections/0/items");

        result.AllValid.Should().BeFalse();
        result.Validations.Single().Errors.Should().Contain(
            error => error.Contains("Invalid coordinates", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task FuzzCql2FilterExpressions_CustomParameterName_SendsConfiguredQueryParameter()
    {
        var requestedQueries = new List<string>();
        var handler = new DelegateMessageHandler(request =>
        {
            requestedQueries.Add(request.RequestUri?.Query ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"error":{"code":400,"message":"Invalid where clause"}}""", Encoding.UTF8, "application/json"),
            };
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };

        var result = await FuzzTestScenarios.FuzzCql2FilterExpressions(
            client, "/rest/services/test/FeatureServer/0/query", new FuzzQueryOptions("where", 3));

        result.SuccessfulAttempts.Should().Be(3);
        requestedQueries.Should().HaveCount(3);
        requestedQueries.Should().OnlyContain(query => query.StartsWith("?where=", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task FuzzUrlParameters_ServiceUnavailableResponse_IsInvalidAndCriticalFailure()
    {
        using var client = CreateStubClient(HttpStatusCode.ServiceUnavailable, """{"error":"unavailable"}""");

        var result = await FuzzTestScenarios.FuzzUrlParameters(
            client, "/rest/services/test/FeatureServer/0/query", ["where"], iterations: 3);

        result.SuccessfulAttempts.Should().Be(0);
        result.CriticalFailures.Should().HaveCount(3);
    }

    [UnitTest]
    public async Task FuzzUrlParameters_Http200EnvelopeWithCode500_IsInvalidAndCriticalFailure()
    {
        using var client = CreateStubClient(HttpStatusCode.OK, """{"error":{"code":500,"message":"Query execution failed"}}""");

        var result = await FuzzTestScenarios.FuzzUrlParameters(
            client, "/rest/services/test/FeatureServer/0/query", ["where"], iterations: 3);

        result.SuccessfulAttempts.Should().Be(0);
        result.CriticalFailures.Should().HaveCount(3);
    }

    [UnitTest]
    public async Task FuzzUrlParameters_HttpRequestException_IsInvalidAndCriticalFailure()
    {
        using var client = CreateThrowingClient(() => new HttpRequestException("connection reset"));

        var result = await FuzzTestScenarios.FuzzUrlParameters(
            client, "/rest/services/test/FeatureServer/0/query", ["where"], iterations: 3);

        result.SuccessfulAttempts.Should().Be(0);
        result.CriticalFailures.Should().HaveCount(3);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", Tiers.Fast)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task BenchmarkAsync_HttpErrorStatus_CountsAsError(HttpStatusCode statusCode)
    {
        using var client = CreateStubClient(statusCode, """{"error":"failed"}""");

        var result = await PerformanceAssertions.BenchmarkAsync(
            () => client.GetAsync("/rest/services/test/FeatureServer/0/query"),
            new BenchmarkOptions(Iterations: 3, OperationName: "error-status", WarmupIterations: 0));

        result.SuccessRate.Should().Be(0);
        result.ErrorCount.Should().Be(3);
    }

    [UnitTest]
    public async Task BenchmarkAsync_Http200GeoServicesErrorEnvelope_CountsAsError()
    {
        const string errorEnvelope = """{"error":{"code":500,"message":"Query failed"}}""";
        using var client = CreateStubClient(HttpStatusCode.OK, errorEnvelope);

        var result = await PerformanceAssertions.BenchmarkAsync(
            () => client.GetAsync("/rest/services/test/FeatureServer/0/query"),
            new BenchmarkOptions(Iterations: 3, OperationName: "error-envelope", WarmupIterations: 0));

        result.SuccessRate.Should().Be(0);
        result.ErrorCount.Should().Be(3);
    }

    [UnitTest]
    public void ShouldMeetCriteria_SmallSampleWithP95AboveLimit_Throws()
    {
        var durations = new List<TimeSpan>
        {
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(150),
        };
        var result = new PerformanceResult
        {
            OperationName = "small-sample",
            Iterations = durations.Count,
            SuccessCount = durations.Count,
            ErrorCount = 0,
            Durations = durations,
        };

        var act = () => result.ShouldMeetCriteria(
            maxAverageTime: TimeSpan.FromMilliseconds(50),
            maxP95Time: TimeSpan.FromMilliseconds(100),
            minSuccessRate: 1.0);

        act.Should().Throw<Exception>();
    }

    [UnitTest]
    public async Task TestCql2SqlInjection_Http500Response_ReportsUnsafe()
    {
        using var client = CreateStubClient(HttpStatusCode.InternalServerError, """{"error":"internal error"}""");

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllSafe.Should().BeFalse();
    }

    [UnitTest]
    public async Task TestCql2SqlInjection_ThrownException_ReportsUnsafe()
    {
        using var client = CreateThrowingClient(() => new HttpRequestException("backend reset"));

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllSafe.Should().BeFalse();
    }

    [UnitTest]
    public async Task TestCql2SqlInjection_Http200TautologyDataResponse_ReportsUnsafe()
    {
        const string dataPayload = """{"features":[{"attributes":{"objectid":1}},{"attributes":{"objectid":2}}]}""";
        using var client = CreateStubClient(HttpStatusCode.OK, dataPayload);

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllSafe.Should().BeFalse();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", Tiers.Fast)]
    [InlineData(HttpStatusCode.OK, """{"error":{"code":500,"message":"Query failed"}}""")]
    [InlineData(HttpStatusCode.BadRequest, "NpgsqlException: syntax error at or near 'OR'")]
    public async Task TestCql2SqlInjection_ServerErrorOrLeakedDatabaseText_ReportsUnsafe(
        HttpStatusCode statusCode,
        string body)
    {
        using var client = CreateStubClient(statusCode, body);

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllSafe.Should().BeFalse();
    }

    [UnitTest]
    public async Task TestCql2SqlInjection_Http200GeoServices400Rejection_ReportsSafe()
    {
        const string rejectionEnvelope = """{"error":{"code":400,"message":"Invalid where clause"}}""";
        using var client = CreateStubClient(HttpStatusCode.OK, rejectionEnvelope);

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllSafe.Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", Tiers.Fast)]
    [InlineData(HttpStatusCode.OK, """{"error":{"code":400,"message":"Invalid where clause"}}""")]
    [InlineData(HttpStatusCode.BadRequest, "")]
    public async Task TestCql2SqlInjection_BadRequestResponse_ReportsRejectedAsBadRequest(
        HttpStatusCode statusCode,
        string body)
    {
        using var client = CreateStubClient(statusCode, body);

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllRejectedAsBadRequest.Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", Tiers.Fast)]
    [InlineData(HttpStatusCode.OK, """{"error":{"code":404,"message":"Layer not found"}}""")]
    [InlineData(HttpStatusCode.TooManyRequests, "")]
    public async Task TestCql2SqlInjection_OtherClientErrorResponse_IsNotRejectedAsBadRequest(
        HttpStatusCode statusCode,
        string body)
    {
        using var client = CreateStubClient(statusCode, body);

        var result = await SecurityTestScenarios.TestCql2SqlInjection(
            client, "/rest/services/test/FeatureServer/0/query", "where");

        result.AllRejectedAsBadRequest.Should().BeFalse();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", Tiers.Fast)]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, """{"error":{"code":500,"message":"Query failed"}}""")]
    public async Task TestXssVulnerability_ServerErrorResponse_ReportsUnsafe(
        HttpStatusCode statusCode,
        string body)
    {
        using var client = CreateStubClient(statusCode, body);

        var result = await SecurityTestScenarios.TestXssVulnerability(
            client, "/ogc/features/collections/0/items", "filter");

        result.AllSafe.Should().BeFalse();
    }

    [UnitTest]
    public async Task TestXssVulnerability_BadRequestResponse_ReportsSafe()
    {
        using var client = CreateStubClient(HttpStatusCode.BadRequest, "Invalid filter");

        var result = await SecurityTestScenarios.TestXssVulnerability(
            client, "/ogc/features/collections/0/items", "filter");

        result.AllSafe.Should().BeTrue();
    }

    [UnitTest]
    public async Task TestXssVulnerability_ThrownException_ReportsUnsafe()
    {
        using var client = CreateThrowingClient(() => new HttpRequestException("backend reset"));

        var result = await SecurityTestScenarios.TestXssVulnerability(
            client, "/ogc/features/collections/0/items", "filter");

        result.AllSafe.Should().BeFalse();
    }

    private static HttpClient CreateStubClient(HttpStatusCode statusCode, string body)
    {
        var handler = new DelegateMessageHandler(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
    }

    private static HttpClient CreateThrowingClient(Func<Exception> exceptionFactory)
    {
        var handler = new DelegateMessageHandler(_ => throw exceptionFactory());
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
    }

    private sealed class DelegateMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
