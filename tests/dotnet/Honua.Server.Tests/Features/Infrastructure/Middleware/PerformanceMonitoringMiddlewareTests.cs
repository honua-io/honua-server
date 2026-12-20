// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

[Collection("Database")]
[Protocol(TestProtocols.TestQuality)]
public class PerformanceMonitoringMiddlewareTests
{

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /test-performance")]
    public async Task PerformanceMiddleware_ShouldTrackRequestMetrics()
    {
        // Arrange
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = true;
                opt.SlowRequestThreshold = TimeSpan.FromMilliseconds(100);
            });
        });

        // Act
        var response = await app.GetAsync("/test");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        performanceMonitor.Received().RecordHttpRequest(
            Arg.Is("GET"),
            Arg.Any<string>(),
            Arg.Is(200),
            Arg.Any<TimeSpan>());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /test-slow")]
    public async Task PerformanceMiddleware_ShouldDetectSlowRequests()
    {
        // Arrange
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = false;
                opt.SlowRequestThreshold = TimeSpan.FromMilliseconds(10); // Very low threshold
            });
        }, addSlowEndpoint: true);

        // Act
        var response = await app.GetAsync("/slow");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        performanceMonitor.Received().RecordHttpRequest(
            Arg.Is("GET"),
            Arg.Any<string>(),
            Arg.Is(200),
            Arg.Any<TimeSpan>());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /test-error")]
    public async Task PerformanceMiddleware_ShouldTrackFailedRequests()
    {
        // Arrange
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = false;
                opt.SlowRequestThreshold = TimeSpan.FromSeconds(1);
            });
        }, addErrorEndpoint: true);

        // Act
        var response = await app.GetAsync("/error");

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        operationScope.Received().WithTag("error", Arg.Any<string>());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /timeout")]
    public async Task PerformanceMiddleware_ShouldCountTimeoutResponsesAsErrors()
    {
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var systemMetricsCollector = Substitute.For<ISystemMetricsCollector>();
        systemMetricsCollector.TrackRequest().Returns(Substitute.For<IDisposable>());

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.AddSingleton(systemMetricsCollector);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = false;
                opt.SlowRequestThreshold = TimeSpan.FromSeconds(1);
            });
        }, addTimeoutEndpoint: true);

        var response = await app.GetAsync("/timeout");

        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        systemMetricsCollector.Received().RecordRequest(Arg.Any<TimeSpan>(), true);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /unmatched")]
    public async Task PerformanceMiddleware_ShouldCollapseUnmatchedRoutesIntoSingleMetricEndpoint()
    {
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = false;
                opt.SlowRequestThreshold = TimeSpan.FromSeconds(1);
            });
        });

        var response = await app.GetAsync("/tenant/acme/widgets/not-a-real-route");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        performanceMonitor.Received().RecordHttpRequest(
            "GET",
            "/{unmatched}",
            StatusCodes.Status404NotFound,
            Arg.Any<TimeSpan>());
        // TagList is an inline array, so NSubstitute argument matchers cannot compare it; read the received call instead.
        var detailedTags = performanceMonitor.ReceivedCalls()
            .Select(call => call.GetArguments())
            .Single(arguments => arguments is ["honua_request_duration_detailed_ms", _, TagList])[2];
        Assert.Contains(new KeyValuePair<string, object?>("endpoint", "/{unmatched}"), (TagList)detailedTags!);
    }

    [IntegrationTheory]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /unmatched")]
    [InlineData("/healthz/random-attacker-label", "/{unmatched}")]
    [InlineData("/healthz/ready/extra", "/{unmatched}")]
    [InlineData("/metrics/random-attacker-label", "/{unmatched}")]
    [InlineData("/healthz/live", "/healthz/live")]
    [InlineData("/HEALTHZ/READY", "/healthz/ready")]
    [InlineData("/healthz/deep", "/healthz/deep")]
    [InlineData("/healthz/metrics", "/healthz/metrics")]
    [InlineData("/metrics", "/metrics")]
    public async Task PerformanceMiddleware_FrameworkEndpointNormalization_RestrictsToExactKnownEndpoints(
        string requestPath,
        string expectedEndpointTag)
    {
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = false;
                opt.SlowRequestThreshold = TimeSpan.FromSeconds(1);
            });
        });

        var response = await app.GetAsync(requestPath);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        performanceMonitor.Received().RecordHttpRequest(
            "GET",
            expectedEndpointTag,
            StatusCodes.Status404NotFound,
            Arg.Any<TimeSpan>());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /test-memory-tracking")]
    public async Task PerformanceMiddleware_WithMemoryTracking_ShouldSampleMemory()
    {
        // Arrange
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var app = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(performanceMonitor);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = true;
                opt.MemorySamplingInterval = 1; // Sample every request for testing
            });
        });

        // Act
        var response = await app.GetAsync("/test");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        performanceMonitor.Received().RecordMemoryUsage(
            Arg.Any<long>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int>());
    }

    [Fact]
    public void PerformanceMonitoringOptions_DefaultValues_ShouldBeReasonable()
    {
        // Arrange & Act
        var options = new PerformanceMonitoringOptions();

        // Assert
        Assert.True(options.EnableMemoryTracking, "Memory tracking should be enabled by default");
        Assert.Equal(TimeSpan.FromSeconds(1), options.SlowRequestThreshold);
        Assert.Equal(100, options.MemorySamplingInterval);
        Assert.True(options.EnableDetailedRequestTracking, "Detailed tracking should be enabled by default");
    }

    [Fact]
    public async Task PerformanceMiddleware_ShouldMaintainActiveRequestCount()
    {
        var deltas = new List<int>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await CreateInFlightAppAsync(deltas, entered, release);

        var requestTask = app.GetTestClient().GetAsync("/in-flight");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([1], deltas);

        release.SetResult();
        var response = await requestTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([1, -1], deltas);
    }

    private static async Task<WebApplication> CreateInFlightAppAsync(
        List<int> deltas,
        TaskCompletionSource entered,
        TaskCompletionSource release)
    {
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);
        performanceMonitor
            .When(m => m.RecordActiveHttpRequestDelta(Arg.Any<int>()))
            .Do(call => deltas.Add(call.Arg<int>()));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(performanceMonitor);
        var metricsCollector = Substitute.For<ISystemMetricsCollector>();
        metricsCollector.TrackRequest().Returns(Substitute.For<IDisposable>());
        builder.Services.AddSingleton(metricsCollector);
        builder.Services.Configure<PerformanceMonitoringOptions>(opt =>
        {
            opt.EnableMemoryTracking = false;
            opt.SlowRequestThreshold = TimeSpan.FromSeconds(5);
        });

        var app = builder.Build();
        app.UseMiddleware<PerformanceMonitoringMiddleware>();
        app.MapGet("/in-flight", async () =>
        {
            entered.SetResult();
            await release.Task;
            return Results.Ok();
        });
        await app.StartAsync();
        return app;
    }

    private async Task<HttpClient> CreateTestAppAsync(
        Action<IServiceCollection>? configureServices = null,
        bool addSlowEndpoint = false,
        bool addErrorEndpoint = false,
        bool addTimeoutEndpoint = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        // Configure services
        configureServices?.Invoke(builder.Services);
        if (!builder.Services.Any(service => service.ServiceType == typeof(ISystemMetricsCollector)))
        {
            var metricsCollector = Substitute.For<ISystemMetricsCollector>();
            metricsCollector.TrackRequest().Returns(Substitute.For<IDisposable>());
            builder.Services.AddSingleton(metricsCollector);
        }

        var app = builder.Build();

        app.UseExceptionHandler(errorApp =>
        {
            errorApp.Run(context =>
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return Task.CompletedTask;
            });
        });

        // Add performance monitoring middleware
        app.UseMiddleware<PerformanceMonitoringMiddleware>();

        // Add test endpoints
        app.MapGet("/test", (HttpContext _) => Results.Ok("test response"));

        if (addSlowEndpoint)
        {
            app.MapGet("/slow", async (HttpContext _) =>
            {
                await Task.Delay(50); // Simulate slow operation
                return Results.Ok("slow response");
            });
        }

        if (addErrorEndpoint)
        {
            app.MapGet("/error", (HttpContext _) => throw new InvalidOperationException("Test error"));
        }

        if (addTimeoutEndpoint)
        {
            app.MapGet("/timeout", (HttpContext _) => Results.StatusCode(StatusCodes.Status408RequestTimeout));
        }

        await app.StartAsync();
        return app.GetTestClient();
    }

}
