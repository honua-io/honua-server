// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

[Collection("HonuaTelemetry")]
[Protocol(TestProtocols.TestQuality)]
public sealed class ServingLatencySamplingTests
{
    private const string ServingInstrument = "honua_serving_request_duration_ms";

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void IsWarmingUp_InsideAndAfterTheWarmUp_OnlyExcludesTheWarmUp()
    {
        var started = DateTimeOffset.Parse("2026-12-04T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var options = new OpsFindingsOptions { ServingLatencyWarmUpMinutes = 10 };

        Assert.True(ServingLatencySampling.IsWarmingUp(started.AddMinutes(9), started, options));
        Assert.False(ServingLatencySampling.IsWarmingUp(started.AddMinutes(10), started, options));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void IsLongLivedConnection_StreamsAndUpgrades_AreNotLatencySamples()
    {
        var eventStream = new DefaultHttpContext();
        eventStream.Response.ContentType = "text/event-stream; charset=utf-8";
        var webSocket = new DefaultHttpContext();
        webSocket.Features.Set<IHttpWebSocketFeature>(new UpgradeRequest());
        var json = new DefaultHttpContext();
        json.Response.ContentType = "application/json";

        Assert.True(ServingLatencySampling.IsLongLivedConnection(eventStream));
        Assert.True(ServingLatencySampling.IsLongLivedConnection(webSocket));
        Assert.False(ServingLatencySampling.IsLongLivedConnection(json));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Middleware_FreshStartWithProbesStreamAndSlowFirstRequests_CountsVolumeButTakesNoLatencySample()
    {
        var operation = $"fresh-start-{Guid.NewGuid():N}";
        await using var app = await StartAppAsync(operation, warmUpMinutes: 120);
        using var client = app.GetTestClient();
        using var metrics = new ServingSamples(operation);
        ResetLatencyReservoir();

        await GetAllAsync(client, "/healthz/ready", "/api/v1/admin/live");
        await GetAllAsync(client, Enumerable.Repeat("/api/v1/admin/slow", 5).ToArray());

        Assert.Equal(6, metrics.Samples.Count);
        Assert.Equal(0, LatencySampleCount());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Middleware_AfterWarmUp_TakesLatencySamplesButNotFromTheEventStream()
    {
        var operation = $"warm-{Guid.NewGuid():N}";
        await using var app = await StartAppAsync(operation, warmUpMinutes: 0);
        using var client = app.GetTestClient();
        using var metrics = new ServingSamples(operation);
        ResetLatencyReservoir();

        await GetAllAsync(client, "/api/v1/admin/live", "/api/v1/admin/slow");

        Assert.Equal(2, metrics.Samples.Count);
        Assert.Equal(1, LatencySampleCount());
    }

    private static void ResetLatencyReservoir() => HonuaTelemetry.ConfigureServingLatency(TimeSpan.FromMinutes(5), 4096);

    private static long LatencySampleCount()
        => HonuaTelemetry.GetServingLatencySnapshot().Protocols.Sum(protocol => protocol.RequestCount);

    private static async Task GetAllAsync(HttpClient client, params string[] paths)
    {
        foreach (var path in paths)
        {
            using var response = await client.GetAsync(path);
            response.EnsureSuccessStatusCode();
        }
    }

    private static async Task<WebApplication> StartAppAsync(string operation, double warmUpMinutes)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.Configure<OpsFindingsOptions>(options => options.ServingLatencyWarmUpMinutes = warmUpMinutes);
        var app = builder.Build();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.Use((context, next) =>
        {
            context.Items[RequestTelemetryClassifier.OperationItemKey] = operation;
            return next(context);
        });
        app.MapGet("/healthz/ready", () => Results.Ok());
        app.MapGet("/api/v1/admin/slow", async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            return Results.Ok();
        });
        app.MapGet("/api/v1/admin/live", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("event: ready\n\n");
        });
        await app.StartAsync();
        return app;
    }

    private sealed class UpgradeRequest : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;

        public Task<System.Net.WebSockets.WebSocket> AcceptAsync(WebSocketAcceptContext context)
            => throw new NotSupportedException();
    }

    private sealed class ServingSamples : IDisposable
    {
        private readonly MeterListener _listener = new();

        public ServingSamples(string operation)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == HonuaTelemetry.ServiceName && instrument.Name == ServingInstrument)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == HonuaTelemetry.Tags.Operation && Equals(tag.Value, operation))
                    {
                        Samples.Enqueue(value);
                    }
                }
            });
            _listener.Start();
        }

        public ConcurrentQueue<double> Samples { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
