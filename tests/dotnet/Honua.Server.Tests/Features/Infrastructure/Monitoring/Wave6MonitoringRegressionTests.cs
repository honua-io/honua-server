// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class Wave6MonitoringHost : IAsyncLifetime
{
    internal WebAppFixture App { get; }

    public Wave6MonitoringHost()
    {
        var prevalidation = Substitute.For<IMetadataCompatibilityPrevalidationService>();
        prevalidation.PrevalidateAsync(default!, default).ReturnsForAnyArgs<Task<MetadataCompatibilityReport>>(
            _ => throw new TimeoutException("wave6 simulated failure"));
        App = new WebAppFixture().ReplaceService(prevalidation);
    }

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.Health)]
[Operation(Operations.Performance)]
public sealed class Wave6MonitoringRegressionTests(Wave6MonitoringHost host) : IClassFixture<Wave6MonitoringHost>
{
    [UnitTheory]
    [InlineData(0)]
    [InlineData(19)]
    public async Task SupportTelemetry_BelowMinSamples_ReportsNullRateAndDurations(long totalRequests)
    {
        var collector = CreateTelemetryCollector(totalRequests, 0);

        var payload = await collector.CollectAsync(CancellationToken.None);

        payload.Metrics.Should().NotBeNull();
        payload.Metrics!.HttpTotalRequests.Should().Be(totalRequests);
        payload.Metrics.HttpServerErrorRate.Should().BeNull();
        payload.Metrics.HttpAvgDurationMs.Should().BeNull();
        payload.Metrics.HttpP95DurationMs.Should().BeNull();
    }

    [UnitTest]
    public async Task SupportTelemetry_AtMinSamplesWithNoErrors_ReportsZeroRateAndDurations()
    {
        var collector = CreateTelemetryCollector(20, 0);

        var payload = await collector.CollectAsync(CancellationToken.None);

        payload.Metrics.Should().NotBeNull();
        payload.Metrics!.HttpTotalRequests.Should().Be(20);
        payload.Metrics.HttpServerErrorRate.Should().Be(0.0);
        payload.Metrics.HttpAvgDurationMs.Should().Be(12.5);
        payload.Metrics.HttpP95DurationMs.Should().Be(28.0);
    }

    [UnitTest]
    public void HttpRequestMetrics_WithNullRateAndDurations_SerializesExplicitNulls()
    {
        var metrics = new HttpRequestMetrics
        {
            TotalRequests = 3,
            TotalServerErrors = 0,
            TotalClientErrors = 0,
            ActiveRequests = 0,
            AvgDurationMs = null,
            MaxDurationMs = null,
            P95DurationMs = null,
            SlowRequests = 0,
            SlowRequestThresholdMs = 500.0,
            ServerErrorRate = null,
        };

        var json = JsonSerializer.Serialize(metrics, MetricsJsonContext.Default.HttpRequestMetrics);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("avgDurationMs").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("maxDurationMs").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("p95DurationMs").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("serverErrorRate").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("totalRequests").GetInt64().Should().Be(3);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/metrics/performance")]
    public async Task PerformanceMetrics_HealthChecksExcluded_ReportsNullsBelowMinimum()
    {
        using var adminClient = host.App.CreateAdminClient();
        for (var i = 0; i < 25; i++)
        {
            using var probe = await adminClient.GetAsync("/healthz/live");
            probe.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var response = await adminClient.GetAsync("/api/v1/metrics/performance");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var http = doc.RootElement.GetProperty("http");
        var total = http.GetProperty("totalRequests").GetInt64();
        var minSamples = host.App.Services
            .GetRequiredService<IOptionsMonitor<OpsFindingsOptions>>()
            .CurrentValue.ServingLatencyMinSampleCount;

        total.Should().BeLessThan(minSamples);
        http.GetProperty("serverErrorRate").ValueKind.Should().Be(JsonValueKind.Null);
        http.GetProperty("avgDurationMs").ValueKind.Should().Be(JsonValueKind.Null);
        http.GetProperty("maxDurationMs").ValueKind.Should().Be(JsonValueKind.Null);
        http.GetProperty("p95DurationMs").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    public void EnhancedExceptionTelemetry_RateLimitedRepeats_StillCountedInStatistics()
    {
        var options = new ExceptionTelemetryOptions
        {
            MaxOccurrencesPerWindow = 2,
            RateLimitWindow = TimeSpan.FromMinutes(1),
            CaptureStackTraces = false,
        };
        using var telemetry = new EnhancedExceptionTelemetry(
            NullLogger<EnhancedExceptionTelemetry>.Instance,
            Options.Create(options));

        for (var i = 0; i < 5; i++)
        {
            telemetry.RecordException(new InvalidOperationException("repeat"), new ExceptionContext
            {
                CorrelationId = $"corr-{i}",
                OperationType = "GET /test"
            });
        }

        var stats = telemetry.GetStatistics();
        stats.TotalExceptions.Should().Be(5);
        stats.MostCommonTypes.Should().ContainSingle(t => t.ExceptionType == nameof(InvalidOperationException) && t.Count == 5);
        telemetry.GetRecentExceptions().Should().HaveCount(2);
    }

    [UnitTest]
    public void ServerErrorLog_ClientCancelledOrDuplicate_RecordsAtMostOnce()
    {
        using var telemetry = CreateExceptionTelemetry();
        var services = new ServiceCollection().AddLogging().AddSingleton(telemetry).BuildServiceProvider();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = CreateHttpContext(services, cts.Token);
        ServerErrorLog.RecordExceptionTelemetry(cancelled, new OperationCanceledException(cts.Token), 500);
        telemetry.GetStatistics().TotalExceptions.Should().Be(0);

        var failing = CreateHttpContext(services, CancellationToken.None);
        var cause = new InvalidOperationException("boom");
        ServerErrorLog.Record(failing, cause, 500);
        ServerErrorLog.RecordExceptionTelemetry(failing, cause, 500);

        telemetry.GetStatistics().TotalExceptions.Should().Be(1);
    }

    [UnitTest]
    public async Task GlobalExceptionMiddleware_RecordsUnhandledServerErrorOnce()
    {
        using var telemetry = CreateExceptionTelemetry();
        var services = new ServiceCollection().AddLogging().AddSingleton(telemetry).BuildServiceProvider();
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Production);
        var middleware = new GlobalExceptionMiddleware(
            _ => throw new InvalidOperationException("unhandled"),
            NullLogger<GlobalExceptionMiddleware>.Instance,
            env,
            Options.Create(new LimitsOptions()));
        var context = CreateHttpContext(services, CancellationToken.None);
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        telemetry.GetStatistics().TotalExceptions.Should().Be(1);
        telemetry.GetRecentExceptions().Should().ContainSingle(e => e.CorrelationId == context.TraceIdentifier);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/performance/enhanced/exceptions/recent")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/exceptions/statistics")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/summary")]
    public async Task EndpointServerError_AppearsInRecentExceptionsStatisticsAndSummary()
    {
        using var adminClient = host.App.CreateAdminClient();
        var baseline = await ReadTotalExceptionsAsync(adminClient, "/api/v1/admin/performance/enhanced/exceptions/statistics");
        var summaryBaseline = await ReadSummaryTotalExceptionsAsync(adminClient);

        using var body = new StringContent("""{"targetEnvironment":"test"}""", Encoding.UTF8, "application/json");
        using var failed = await adminClient.PostAsync("/api/v1/admin/metadata/prevalidate", body);
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var correlationId = failed.Headers.TryGetValues("X-Correlation-ID", out var values)
            ? values.FirstOrDefault()
            : null;
        if (string.IsNullOrEmpty(correlationId))
        {
            using var errDoc = JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
            correlationId = errDoc.RootElement.TryGetProperty("correlationId", out var prop) ? prop.GetString() : null;
        }

        using var recentResponse = await adminClient.GetAsync("/api/v1/admin/performance/enhanced/exceptions/recent");
        recentResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var recentDoc = JsonDocument.Parse(await recentResponse.Content.ReadAsStringAsync());
        var matches = recentDoc.RootElement.GetProperty("exceptions").EnumerateArray()
            .Where(item => item.GetProperty("exceptionType").GetString() == nameof(TimeoutException))
            .ToList();
        matches.Should().NotBeEmpty();
        matches[0].GetProperty("occurredAt").GetDateTime().Should().NotBe(default);
        matches[0].GetProperty("classification").GetProperty("category").GetString().Should().NotBeNullOrWhiteSpace();
        if (!string.IsNullOrEmpty(correlationId))
        {
            matches.Should().Contain(item => item.GetProperty("correlationId").GetString() == correlationId);
        }

        var after = await ReadTotalExceptionsAsync(adminClient, "/api/v1/admin/performance/enhanced/exceptions/statistics");
        var summaryAfter = await ReadSummaryTotalExceptionsAsync(adminClient);
        after.Should().Be(baseline + 1);
        summaryAfter.Should().Be(summaryBaseline + 1);
    }

    private static async Task<long> ReadTotalExceptionsAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("totalExceptions").GetInt64();
    }

    private static async Task<long> ReadSummaryTotalExceptionsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/admin/performance/enhanced/summary");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("exceptionStatistics").GetProperty("totalExceptions").GetInt64();
    }

    private static EnhancedExceptionTelemetry CreateExceptionTelemetry()
        => new(NullLogger<EnhancedExceptionTelemetry>.Instance, Options.Create(new ExceptionTelemetryOptions
        {
            CaptureStackTraces = false,
        }));

    private static DefaultHttpContext CreateHttpContext(IServiceProvider services, CancellationToken aborted)
        => new()
        {
            RequestServices = services,
            RequestAborted = aborted,
            TraceIdentifier = $"trace-{Guid.NewGuid():N}",
            Request = { Method = HttpMethods.Get, Path = "/api/v1/test" },
        };

    private static SupportTelemetrySnapshotCollector CreateTelemetryCollector(long totalRequests, long serverErrors)
    {
        var httpProvider = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        httpProvider.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot
        {
            TotalRequests = totalRequests,
            TotalServerErrors = serverErrors,
            AvgDurationMs = 12.5,
            MaxDurationMs = 40.0,
            P95DurationMs = 28.0,
        });
        var findingsOptions = Substitute.For<IOptionsMonitor<OpsFindingsOptions>>();
        findingsOptions.CurrentValue.Returns(new OpsFindingsOptions { ServingLatencyMinSampleCount = 20 });
        var services = new ServiceCollection()
            .AddSingleton(httpProvider)
            .AddSingleton(findingsOptions)
            .BuildServiceProvider();
        var identity = Substitute.For<IServerInstanceIdentity>();
        identity.InstanceId.Returns("w6-test-instance");
        var pushOptions = Substitute.For<IOptionsMonitor<SupportTelemetryPushOptions>>();
        pushOptions.CurrentValue.Returns(new SupportTelemetryPushOptions { IncludeOpsFindings = false });
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions()));
        return new SupportTelemetrySnapshotCollector(
            new SupportTelemetrySnapshotSources(identity, buffer, services.GetRequiredService<IServiceScopeFactory>()),
            pushOptions);
    }
}
