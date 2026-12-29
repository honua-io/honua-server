// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Performance;

namespace Honua.Server.Tests.Comprehensive;

[Protocol(TestProtocols.TestQuality)]
public sealed class TestKitScenarioHelperTests
{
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

    private static HttpClient CreateStubClient(HttpStatusCode statusCode, string body)
    {
        var handler = new DelegateMessageHandler(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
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
