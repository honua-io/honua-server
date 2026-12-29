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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
            Arg.Is<HttpRequestMetric>(m => m.Method == "GET" && m.StatusCode == 200));
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /test-slow")]
    public async Task PerformanceMiddleware_ShouldDetectSlowRequests()
    {
        const int slowRequestDetectedEventId = 6001;

        var (slowStatus, slowLogs) = await InvokeWithSlowRequestCaptureAsync(
            "/slow",
            TimeSpan.FromMilliseconds(10),
            addSlowEndpoint: true);
        Assert.Equal(HttpStatusCode.OK, slowStatus);
        var warning = Assert.Single(slowLogs, e => e.EventId.Id == slowRequestDetectedEventId);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.Contains("/slow", warning.Message, StringComparison.Ordinal);

        var (fastStatus, fastLogs) = await InvokeWithSlowRequestCaptureAsync(
            "/test",
            TimeSpan.FromSeconds(10),
            addSlowEndpoint: false);
        Assert.Equal(HttpStatusCode.OK, fastStatus);
        Assert.DoesNotContain(fastLogs, e => e.EventId.Id == slowRequestDetectedEventId);
    }

    [UnitTheory]
    [InlineData("/geospatial.v1.FeatureService/Query", true)]
    [InlineData("/rest/services/demo/FeatureServer/0/query", false)]
    public async Task PerformanceMiddleware_Http200ProtocolError_RecordsEffectiveStatusCodeInHttpRequestMetric(
        string path,
        bool isGrpc)
    {
        var performanceMonitor = CreateSubstituteMonitor();
        var systemMetrics = Substitute.For<ISystemMetricsCollector>();
        systemMetrics.TrackRequest().Returns(Substitute.For<IDisposable>());
        var middleware = new PerformanceMonitoringMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                if (isGrpc)
                {
                    ctx.Response.Headers["grpc-status"] = "13";
                }
                else
                {
                    ServedOutcome.RecordError(ctx, StatusCodes.Status500InternalServerError, StatusCodes.Status500InternalServerError);
                }

                return Task.CompletedTask;
            },
            NullLogger<PerformanceMonitoringMiddleware>.Instance,
            performanceMonitor,
            systemMetrics,
            Options.Create(new PerformanceMonitoringOptions { EnableMemoryTracking = false }));

        await InvokeAsync(middleware, path);

        performanceMonitor.Received(1).RecordHttpRequest(
            Arg.Is<HttpRequestMetric>(m => m.StatusCode == StatusCodes.Status500InternalServerError));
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
            Arg.Is<HttpRequestMetric>(m =>
                m.Method == "GET" &&
                m.Endpoint == "/{unmatched}" &&
                m.StatusCode == StatusCodes.Status404NotFound));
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
            Arg.Is<HttpRequestMetric>(m =>
                m.Method == "GET" &&
                m.Endpoint == expectedEndpointTag &&
                m.StatusCode == StatusCodes.Status404NotFound));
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

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task PerformanceMiddleware_ExcludesProbesAndMonitoringFromServingSnapshot()
    {
        var monitor = new DefaultPerformanceMonitor();
        var middleware = CreateDirectMiddleware(monitor, static async ctx =>
        {
            if (ctx.Request.Path == "/collections")
            {
                await Task.Delay(5);
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
        });

        await InvokeAsync(middleware, "/healthz/live");
        await InvokeAsync(middleware, "/metrics");
        await InvokeAsync(middleware, "/api/v1/metrics/performance");
        Assert.Equal(0, monitor.GetHttpRequestMetricsSnapshot().TotalRequests);

        await InvokeAsync(middleware, "/collections");
        var afterServing = monitor.GetHttpRequestMetricsSnapshot();
        Assert.Equal(1, afterServing.TotalRequests);
        Assert.Equal(1, afterServing.TotalServerErrors);
        Assert.True(afterServing.AvgDurationMs > 0);

        await InvokeAsync(middleware, "/healthz/live");
        await InvokeAsync(middleware, "/metrics");
        await InvokeAsync(middleware, "/api/v1/metrics/performance");
        var afterProbes = monitor.GetHttpRequestMetricsSnapshot();
        Assert.Equal(afterServing.TotalRequests, afterProbes.TotalRequests);
        Assert.Equal(afterServing.TotalServerErrors, afterProbes.TotalServerErrors);
        Assert.Equal(afterServing.AvgDurationMs, afterProbes.AvgDurationMs);
        Assert.Equal(afterServing.MaxDurationMs, afterProbes.MaxDurationMs);
        Assert.Equal(afterServing.P95DurationMs, afterProbes.P95DurationMs);
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task PerformanceMiddleware_CountsGrpcServerErrorStatusFromHttp200()
    {
        var monitor = new DefaultPerformanceMonitor();
        var systemMetrics = Substitute.For<ISystemMetricsCollector>();
        systemMetrics.TrackRequest().Returns(Substitute.For<IDisposable>());
        var middleware = new PerformanceMonitoringMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.Headers["grpc-status"] = "13";
                return Task.CompletedTask;
            },
            NullLogger<PerformanceMonitoringMiddleware>.Instance,
            monitor,
            systemMetrics,
            Options.Create(new PerformanceMonitoringOptions { EnableMemoryTracking = false }));

        await InvokeAsync(middleware, "/geospatial.v1.FeatureService/Query");

        var snapshot = monitor.GetHttpRequestMetricsSnapshot();
        Assert.Equal(1, snapshot.TotalRequests);
        Assert.Equal(1, snapshot.TotalServerErrors);
        systemMetrics.Received().RecordRequest(Arg.Any<TimeSpan>(), true);
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task PerformanceMiddleware_ExcludesLongLivedSseDurationFromSnapshot()
    {
        var monitor = new DefaultPerformanceMonitor();
        var middleware = CreateDirectMiddleware(monitor, static async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            if (ctx.Request.Path == "/mcp")
            {
                ctx.Response.ContentType = "text/event-stream";
                await Task.Delay(30);
            }
        });

        await InvokeAsync(middleware, "/collections");
        var beforeStream = monitor.GetHttpRequestMetricsSnapshot();

        await InvokeAsync(middleware, "/mcp");
        var afterStream = monitor.GetHttpRequestMetricsSnapshot();

        Assert.Equal(beforeStream.TotalRequests + 1, afterStream.TotalRequests);
        Assert.Equal(beforeStream.AvgDurationMs, afterStream.AvgDurationMs);
        Assert.Equal(beforeStream.MaxDurationMs, afterStream.MaxDurationMs);
        Assert.Equal(beforeStream.P95DurationMs, afterStream.P95DurationMs);
    }

    [Theory]
    [InlineData("GET", "GET")]
    [InlineData("post", "POST")]
    [InlineData("Patch", "PATCH")]
    [InlineData("DELETE", "DELETE")]
    [InlineData("M00001", "OTHER")]
    [InlineData("PROPFIND", "OTHER")]
    [InlineData("ARBITRARY_CUSTOM_VERB", "OTHER")]
    [Trait("Tier", "Fast")]
    public async Task PerformanceMiddleware_NormalizesUnknownHttpMethodsToOtherAcrossAllMetricInstruments(
        string rawMethod,
        string expectedMethodTag)
    {
        var (middleware, performanceMonitor, operationScope) = CreateMockedDetailedMiddleware();
        var context = new DefaultHttpContext();
        context.Request.Method = rawMethod;
        context.Request.Path = "/healthz/live";
        context.Request.ContentLength = 64;

        await middleware.InvokeAsync(context);

        operationScope.Received().WithTag("method", expectedMethodTag);
        performanceMonitor.Received().RecordHttpRequest(
            Arg.Is<HttpRequestMetric>(m => m.Method == expectedMethodTag));

        var histogramCalls = performanceMonitor.ReceivedCalls()
            .Select(call => call.GetArguments())
            .Where(arguments => arguments is ["honua_request_duration_detailed_ms" or "honua_request_size_bytes", _, TagList])
            .ToArray();
        Assert.Equal(2, histogramCalls.Length);
        foreach (var arguments in histogramCalls)
        {
            Assert.Contains(new KeyValuePair<string, object?>("method", expectedMethodTag), (TagList)arguments[2]!);
        }
    }

    private static (PerformanceMonitoringMiddleware Middleware, IPerformanceMonitor Monitor, IOperationScope Scope)
        CreateMockedDetailedMiddleware()
    {
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);

        var systemMetrics = Substitute.For<ISystemMetricsCollector>();
        systemMetrics.TrackRequest().Returns(Substitute.For<IDisposable>());
        var middleware = new PerformanceMonitoringMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            NullLogger<PerformanceMonitoringMiddleware>.Instance,
            performanceMonitor,
            systemMetrics,
            Options.Create(new PerformanceMonitoringOptions
            {
                EnableMemoryTracking = false,
                EnableDetailedRequestTracking = true,
            }));
        return (middleware, performanceMonitor, operationScope);
    }

    private static PerformanceMonitoringMiddleware CreateDirectMiddleware(
        DefaultPerformanceMonitor monitor,
        RequestDelegate next)
    {
        var systemMetrics = Substitute.For<ISystemMetricsCollector>();
        systemMetrics.TrackRequest().Returns(Substitute.For<IDisposable>());
        return new PerformanceMonitoringMiddleware(
            next,
            NullLogger<PerformanceMonitoringMiddleware>.Instance,
            monitor,
            systemMetrics,
            Options.Create(new PerformanceMonitoringOptions { EnableMemoryTracking = false }));
    }

    private static Task InvokeAsync(PerformanceMonitoringMiddleware middleware, string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        return middleware.InvokeAsync(context);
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

    private static IPerformanceMonitor CreateSubstituteMonitor()
    {
        var performanceMonitor = Substitute.For<IPerformanceMonitor>();
        var operationScope = Substitute.For<IOperationScope>();
        performanceMonitor.StartOperation(Arg.Any<string>()).Returns(operationScope);
        operationScope.WithTag(Arg.Any<string>(), Arg.Any<string>()).Returns(operationScope);
        return performanceMonitor;
    }

    private async Task<(HttpStatusCode StatusCode, IReadOnlyList<CapturedLogEntry> Logs)> InvokeWithSlowRequestCaptureAsync(
        string path,
        TimeSpan threshold,
        bool addSlowEndpoint)
    {
        var logger = new CapturingLogger<PerformanceMonitoringMiddleware>();
        var monitor = CreateSubstituteMonitor();
        var client = await CreateTestAppAsync(services =>
        {
            services.AddSingleton(monitor);
            services.AddSingleton<ILogger<PerformanceMonitoringMiddleware>>(logger);
            services.Configure<PerformanceMonitoringOptions>(opt =>
            {
                opt.EnableMemoryTracking = false;
                opt.SlowRequestThreshold = threshold;
            });
        }, addSlowEndpoint: addSlowEndpoint);

        var response = await client.GetAsync(path);
        monitor.Received().RecordHttpRequest(
            Arg.Is<HttpRequestMetric>(m => m.Method == "GET" && m.StatusCode == 200));
        return (response.StatusCode, logger.Entries);
    }

    private sealed record CapturedLogEntry(LogLevel LogLevel, EventId EventId, string Message);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<CapturedLogEntry> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new CapturedLogEntry(logLevel, eventId, formatter(state, exception)));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

}
