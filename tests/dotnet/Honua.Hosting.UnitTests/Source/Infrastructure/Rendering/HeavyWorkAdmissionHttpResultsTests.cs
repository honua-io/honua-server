// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Query)]
public sealed class HeavyWorkAdmissionHttpResultsTests
{
    private const long TwoGiB = 2L * 1024L * 1024L * 1024L;

    [UnitTest]
    public async Task TryAcquireAsync_WhenGateNotRegistered_PassesThroughWithoutError()
    {
        var context = CreateHttpContext("/api/v1/staticmap", gate: null);

        var (lease, error) = await HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, "staticmap.render");

        lease.Should().BeNull();
        error.Should().BeNull();
    }

    [UnitTest]
    public async Task TryAcquireAsync_OgcCoveragesUnderMemoryPressure_Writes503ProblemDetailsWithRetryAfter()
    {
        using var gate = CreatePressuredGate(retryAfterSeconds: 5);
        var context = CreateHttpContext("/ogc/coverages/collections/1/coverage", gate);

        var (lease, error) = await HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, "ogc-coverages.export");

        lease.Should().BeNull();
        error.Should().NotBeNull();

        await error!.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Retry-After"].ToString().Should().Be("5");
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        context.Response.ContentType.Should().StartWith("application/problem+json");
    }

    [UnitTest]
    public async Task TryAcquireAsync_MapServerExportUnderMemoryPressure_WritesGeoServicesBackpressureEnvelope()
    {
        using var gate = CreatePressuredGate(retryAfterSeconds: 6);
        var context = CreateHttpContext("/rest/services/default/MapServer/export", gate);

        var (lease, error) = await HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, "mapserver.export");

        lease.Should().BeNull();
        error.Should().NotBeNull();

        await error!.ExecuteAsync(context);

        context.Response.Headers["Retry-After"].ToString().Should().Be("6");
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        var body = await ReadBodyAsync(context);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(503);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WmsGetMapUnderMemoryPressure_WritesWmsServiceExceptionWithRetryAfter()
    {
        using var gate = CreatePressuredGate(retryAfterSeconds: 4);
        var context = CreateHttpContext("/rest/services/default/MapServer/WMS", gate);
        context.Request.QueryString = new QueryString("?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0");

        var (lease, error) = await HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, "wms.getmap");

        lease.Should().BeNull();
        error.Should().NotBeNull();

        await error!.ExecuteAsync(context);

        context.Response.Headers["Retry-After"].ToString().Should().Be("4");
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        var body = await ReadBodyAsync(context);
        body.Should().Contain("ServiceExceptionReport");
        body.Should().Contain("service_unavailable");
    }

    [UnitTest]
    public async Task TryAcquireAsync_NoTimeoutConfigured_OtherOperationsStillShedImmediately()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1 }, probe);
        using var active = await gate.TryAcquireAsync("staticmap.render");
        var context = CreateHttpContext("/rest/services/default/MapServer/export", gate);

        var pending = HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, "mapserver.export").AsTask();
        var shedImmediately = pending.IsCompletedSuccessfully;
        active.Dispose();
        var (lease, error) = await pending;
        lease?.Dispose();

        shedImmediately.Should().BeTrue();
        lease.Should().BeNull();
        error.Should().NotBeNull();
        gate.WaitingOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WmsBurstFillsQueue_WritesRetryAfterAndAdmitsWaitingRequestOnDrain()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, MaxQueuedOperations = 1, RetryAfterSeconds = 3 },
            probe);
        var work = new HeavyWorkOperation("wms.getmap", DefaultAcquireTimeoutMs: 250);
        var context = CreateHttpContext("/rest/services/default/MapServer/WMS", gate);
        context.Request.QueryString = new QueryString("?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0");

        using var active = await gate.TryAcquireAsync("mapserver.export");
        var queued = gate.TryAcquireAsync(work).AsTask();
        var overflow = HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, work).AsTask();

        queued.IsCompleted.Should().BeFalse();
        var shedImmediately = overflow.IsCompletedSuccessfully;
        active.Dispose();
        using var admitted = await queued;
        admitted.IsAdmitted.Should().BeTrue();
        admitted.Dispose();

        var (lease, error) = await overflow;
        lease?.Dispose();
        shedImmediately.Should().BeTrue();
        lease.Should().BeNull();
        error.Should().NotBeNull();
        await error!.ExecuteAsync(context);
        context.Response.Headers["Retry-After"].ToString().Should().Be("3");
        (await ReadBodyAsync(context)).Should().Contain("service_unavailable");
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WcsGetCoverageUnderMemoryPressure_Writes503OwsExceptionWithRetryAfter()
    {
        using var gate = CreatePressuredGate(retryAfterSeconds: 5);
        var context = CreateHttpContext("/ogc/wcs/default", gate);
        context.Request.QueryString = new QueryString("?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1");

        var (lease, error) = await HeavyWorkAdmissionHttpResults.TryAcquireAsync(context, "wcs.getcoverage");

        lease.Should().BeNull();
        error.Should().NotBeNull();

        await error!.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Retry-After"].ToString().Should().Be("5");
        var body = await ReadBodyAsync(context);
        body.Should().Contain("ExceptionReport");
    }

    [UnitTest]
    public async Task TryAcquireWithPriorLeaseAsync_WhenShed_DisposesPriorLeaseImmediately()
    {
        using var gate = CreatePressuredGate(retryAfterSeconds: 5);
        var context = CreateHttpContext("/ogc/coverages/collections/1/coverage", gate);
        using var priorLease = new TrackingDisposable();

        var (lease, error) = await HeavyWorkAdmissionHttpResults.TryAcquireWithPriorLeaseAsync(
            context,
            "ogc-coverages.export",
            (priorLease, CancellationToken.None));

        lease.Should().BeNull();
        error.Should().NotBeNull();
        priorLease.DisposedCount.Should().Be(1);
    }

    private static HeavyWorkAdmissionGate CreatePressuredGate(int retryAfterSeconds)
    {
        var probe = new FakeMemoryPressureProbe(
            memoryLoadBytes: (long)(TwoGiB * 0.91),
            totalAvailableMemoryBytes: TwoGiB);
        return new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions
            {
                MaxConcurrentOperations = 2,
                MemoryHighWaterMarkRatio = 0.85,
                MemoryPressureRetryAfterSeconds = retryAfterSeconds
            },
            probe);
    }

    private static DefaultHttpContext CreateHttpContext(string path, HeavyWorkAdmissionGate? gate)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (gate is not null)
        {
            services.AddSingleton(gate);
        }

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            TraceIdentifier = "trace-heavy-work-test"
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public int DisposedCount { get; private set; }

        public void Dispose() => DisposedCount++;
    }
}
