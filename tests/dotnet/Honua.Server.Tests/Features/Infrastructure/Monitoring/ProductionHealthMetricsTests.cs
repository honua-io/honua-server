// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.RateLimiting;
using Honua.Server.Features.HealthCheck;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Collection("HonuaTelemetry")]
public sealed class ProductionHealthMetricsTests : IDisposable
{
    public void Dispose() => ResetServingWindow();

    [Fact]
    public void IsHealthy_IgnoresHistoricalDatabaseTimeoutsAndFailures()
    {
        var metrics = CreateHealthyMetrics();
        metrics.ConnectionAcquisitionTimeouts = 4;
        metrics.ConnectionAcquisitionFailures = 2;

        metrics.IsHealthy().Should().BeTrue();
    }

    [Fact]
    public void GetAlertConditions_IgnoresHistoricalDatabaseTimeoutsAndFailures()
    {
        var metrics = CreateHealthyMetrics();
        metrics.ConnectionAcquisitionTimeouts = 4;
        metrics.ConnectionAcquisitionFailures = 2;

        metrics.GetAlertConditions().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(0, 0, true)]
    [InlineData(0, 1, true)]
    [InlineData(7, 3, true)]
    [InlineData(180, 20, true)]
    [InlineData(50, 450, false)]
    public async Task CheckHealthAsync_CacheLookups_JudgesTheRatioOnlyAfterEnoughTraffic(
        long hits, long misses, bool expectedCacheHealthy)
    {
        var tracker = Substitute.For<IActiveDbConnectionTracker>();
        using var pool = new ConnectionPoolMetrics(tracker);
        var cache = Substitute.For<ICacheMetricsSnapshotProvider>();
        cache.GetCacheMetricsSnapshot().Returns(new CacheMetricsSnapshot { TotalHits = hits, TotalMisses = misses });
        var requests = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        requests.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot());
        using var services = new ServiceCollection().AddOptions<OpsFindingsOptions>().Services.BuildServiceProvider();
        using var collector = new ProductionMetricsCollector(pool, tracker, cache, requests,
            NullLogger<ProductionMetricsCollector>.Instance, services);
        var check = new ProductionMetricsHealthCheck(collector, NullLogger<ProductionMetricsHealthCheck>.Instance);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        var metrics = collector.GetHealthMetrics();
        var judged = hits + misses >= new OpsFindingsOptions().CacheHitRatioMinLookups;
        metrics.GetAlertConditions().Any(alert => alert.StartsWith("Low cache hit ratio", StringComparison.Ordinal))
            .Should().Be(!expectedCacheHealthy);
        result.Data["cacheLookups"].Should().Be(hits + misses);
        if (judged)
        {
            result.Data["cacheSampleStatus"].Should().Be("available");
            result.Data["cacheHitRatio"].Should().Be((double)hits / (hits + misses));
        }
        else
        {
            result.Data["cacheSampleStatus"].Should().Be("not enough traffic yet");
            result.Data.Should().NotContainKey("cacheHitRatio");
            // Process-wide memory pressure and the shared serving error window can degrade the status on their own.
            if (result.Status == HealthStatus.Healthy)
            {
                result.Description.Should().Contain("not seen enough traffic");
            }
        }
    }

    [UnitTheory]
    [InlineData(false, 0.0, true)]
    [InlineData(true, 0.0, false)]
    [InlineData(true, 0.7, false)]
    [InlineData(true, 0.8, true)]
    public void IsHealthy_CacheLookups_OnlyAppliesThresholdAfterEnoughTraffic(
        bool hasEnoughLookups, double hitRatio, bool expectedHealthy)
    {
        var metrics = CreateHealthyMetrics();
        metrics.HasEnoughCacheLookups = hasEnoughLookups;
        metrics.CacheHitRatio = hitRatio;

        metrics.IsHealthy().Should().Be(expectedHealthy);
        metrics.GetAlertConditions().Should().HaveCount(expectedHealthy ? 0 : 1);
    }

    [UnitTest]
    public void GetAlertConditions_NotEnoughCacheLookups_PreservesOtherAlerts()
    {
        var metrics = CreateHealthyMetrics();
        metrics.HasEnoughCacheLookups = false;
        metrics.CacheHitRatio = 0;
        metrics.DatabaseConnectionPoolUtilization = 0.9;
        metrics.ErrorRate = 0.1;
        metrics.MemoryPressureLevel = "critical";

        metrics.IsHealthy().Should().BeFalse();
        metrics.GetAlertConditions().Should().HaveCount(3)
            .And.NotContain(alert => alert.StartsWith("Low cache hit ratio", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData(10, 1, null)]
    [InlineData(19, 19, null)]
    [InlineData(20, 2, 0.1)]
    [InlineData(20, 0, 0.0)]
    [InlineData(0, 0, null)]
    public void WindowedErrorRate_JudgesOnlyAfterTheMinimumSample(long requests, long errors, double? expected)
    {
        double? rate = ProductionMetricsCollector.WindowedErrorRate(requests, errors, new OpsFindingsOptions().ServingLatencyMinSampleCount);

        rate.Should().Be(expected);
    }

    [UnitTheory]
    [InlineData(1_500, 8_000, "low")]
    [InlineData(1_500, 2_000, "high")]
    [InlineData(1_900, 2_000, "critical")]
    [InlineData(3_000, 16_000, "low")]
    [InlineData(500, 0, "low")]
    public void MemoryPressureLevel_IsRelativeToTheMemoryLimit(long usedMb, long limitMb, string expected)
    {
        const long Mb = 1024 * 1024;

        ProductionMetricsCollector.ClassifyMemoryPressure(usedMb * Mb, limitMb * Mb).Should().Be(expected);
    }

    [UnitTest]
    public async Task CheckHealthAsync_TooFewServedRequests_IsHealthyAndSaysSo()
    {
        ServeFailedRequests(new OpsFindingsOptions().ServingLatencyMinSampleCount - 1);

        var result = await CheckProductionMetricsAsync();

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Description.Should().Contain("to judge the error rate");
        result.Data["errorRateSampleStatus"].Should().Be("not enough requests measured yet");
        result.Data.Should().NotContainKey("errorRate");
    }

    [UnitTest]
    public async Task CheckHealthAsync_EnoughFailedRequests_IsDegradedWithTheRate()
    {
        ServeFailedRequests(new OpsFindingsOptions().ServingLatencyMinSampleCount);

        var result = await CheckProductionMetricsAsync();

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Data["errorRateSampleStatus"].Should().Be("available");
        result.Data["errorRate"].Should().Be(1.0);
    }

    [UnitTest]
    public void CacheHitRatioGauge_DoesNotEmitObservationBeforeEnoughLookups()
    {
        var tracker = Substitute.For<IActiveDbConnectionTracker>();
        using var pool = new ConnectionPoolMetrics(tracker);
        var cache = Substitute.For<ICacheMetricsSnapshotProvider>();
        var snapshot = new CacheMetricsSnapshot { TotalHits = 0, TotalMisses = 0 };
        cache.GetCacheMetricsSnapshot().Returns(_ => snapshot);
        var requests = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        requests.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot());
        using var services = new ServiceCollection().AddOptions<OpsFindingsOptions>().Services.BuildServiceProvider();
        using var collector = new ProductionMetricsCollector(pool, tracker, cache, requests,
            NullLogger<ProductionMetricsCollector>.Instance, services);

        var observed = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Honua.Production.Metrics" && instrument.Name == "honua_cache_hit_ratio")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, _, _) => observed.Add(measurement));
        listener.Start();

        listener.RecordObservableInstruments();
        observed.Should().BeEmpty();
        collector.GetHealthMetrics().GetAlertConditions()
            .Should().NotContain(alert => alert.StartsWith("Low cache hit ratio", StringComparison.Ordinal));

        snapshot = new CacheMetricsSnapshot { TotalHits = 10, TotalMisses = 189 };
        listener.RecordObservableInstruments();
        observed.Should().BeEmpty();

        snapshot = new CacheMetricsSnapshot { TotalHits = 150, TotalMisses = 50 };
        listener.RecordObservableInstruments();
        observed.Should().ContainSingle().Which.Should().BeApproximately(0.75, 0.000001);
    }

    [UnitTest]
    public async Task GetHealthMetrics_RateLimitViolations_ReflectsMiddlewareRejections()
    {
        var tracker = Substitute.For<IActiveDbConnectionTracker>();
        using var pool = new ConnectionPoolMetrics(tracker);
        var cache = Substitute.For<ICacheMetricsSnapshotProvider>();
        cache.GetCacheMetricsSnapshot().Returns(new CacheMetricsSnapshot());
        var requests = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        requests.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot());
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var collector = new ProductionMetricsCollector(pool, tracker, cache, requests,
            NullLogger<ProductionMetricsCollector>.Instance, services);

        var baseline = collector.GetHealthMetrics().RateLimitViolations;

        var policyStore = Substitute.For<IRateLimitPolicyStore>();
        var middleware = new RateLimitingMiddleware(
            context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            new RateLimitingDependencies
            {
                PolicyStore = policyStore,
                Options = Options.Create(new RateLimitingOptions { Enabled = true, GlobalRequestsPerMinute = 1 }),
                Logger = NullLogger<RateLimitingMiddleware>.Instance,
                CounterStore = new ShardedRateLimitCounterStore(16, 4)
            });

        await middleware.InvokeAsync(CreateRateLimitContext("198.51.100.77", services));
        var rejected = CreateRateLimitContext("198.51.100.77", services);
        await middleware.InvokeAsync(rejected);

        rejected.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        collector.GetHealthMetrics().RateLimitViolations.Should().Be(baseline + 1);
    }

    [UnitTest]
    public void Gen0CollectionTracker_TracksOnlyActualCollectionCountIncreases()
    {
        var tracker = new Gen0CollectionTracker();
        var t1 = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddSeconds(5);
        var t3 = t1.AddSeconds(10);
        var t4 = t1.AddSeconds(15);

        tracker.Observe(10, t1).Should().BeNull();
        tracker.Observe(10, t2).Should().BeNull();
        tracker.Observe(11, t3).Should().Be(t3);
        tracker.Observe(11, t4).Should().Be(t3);
    }

    private static DefaultHttpContext CreateRateLimitContext(string remoteIp, IServiceProvider requestServices)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/collections";
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.RequestServices = requestServices;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static void ResetServingWindow() => HonuaTelemetry.ConfigureServingLatency(TimeSpan.FromMinutes(5), 4096);

    private static void ServeFailedRequests(long count)
    {
        ResetServingWindow();
        for (var request = 0; request < count; request++)
        {
            HonuaTelemetry.RecordServingLatencySample("ogc-api", statusCode: 500, durationMs: 12);
        }
    }

    private static async Task<HealthCheckResult> CheckProductionMetricsAsync()
    {
        var tracker = Substitute.For<IActiveDbConnectionTracker>();
        using var pool = new ConnectionPoolMetrics(tracker);
        var cache = Substitute.For<ICacheMetricsSnapshotProvider>();
        cache.GetCacheMetricsSnapshot().Returns(new CacheMetricsSnapshot());
        var requests = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        requests.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot());
        using var services = new ServiceCollection().BuildServiceProvider();
        using var collector = new ProductionMetricsCollector(pool, tracker, cache, requests,
            NullLogger<ProductionMetricsCollector>.Instance, services);
        return await new ProductionMetricsHealthCheck(collector, NullLogger<ProductionMetricsHealthCheck>.Instance)
            .CheckHealthAsync(new HealthCheckContext());
    }

    private static ProductionHealthMetrics CreateHealthyMetrics()
    {
        return new ProductionHealthMetrics
        {
            MemoryUsageBytes = 512 * 1024 * 1024,
            MemoryPressureLevel = "low",
            DatabaseConnectionPoolUtilization = 0.5,
            HasDatabaseConnectionPoolUtilization = true,
            CacheHitRatio = 0.95,
            CacheLookups = 1_000,
            HasEnoughCacheLookups = true,
            TotalQueries = 100,
            TotalErrors = 2,
            ErrorRate = 0.02,
            ActiveConnections = 2,
            ConnectionAcquisitionTimeouts = 0,
            ConnectionAcquisitionFailures = 0,
            RateLimitViolations = 0,
            Timestamp = DateTimeOffset.UtcNow
        };
    }
}
