// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageSamplingTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class StaticOptionsMonitor(LayerUsageOptions value) : IOptionsMonitor<LayerUsageOptions>
    {
        public LayerUsageOptions CurrentValue => value;

        public LayerUsageOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<LayerUsageOptions, string?> listener) => null;
    }

    private static DefaultHttpContext CreateHttpContext(string path, string query, string? userId = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        if (userId is not null)
        {
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "TestAuth"));
        }

        return context;
    }

    [UnitTest]
    public async Task InvokeAsync_WmsGetMapWithSamplerOn_RecordsLayerAndCaller()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        var middleware = new LayerUsageSamplingMiddleware(
            static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("png-map-data"));
            },
            store,
            options,
            clock);
        var context = CreateHttpContext(
            "/wms",
            "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels,roads&BBOX=-122,47,-121,48&token=secret-value",
            "alice");

        await middleware.InvokeAsync(context);

        var rows = store.ListSince();
        rows.Should().ContainSingle();
        var row = rows[0];
        row.Protocol.Should().Be("wms");
        row.Operation.Should().Be("GetMap");
        row.LayerIds.Should().Equal("parcels", "roads");
        row.CallerId.Should().Be("alice");
        row.Bbox.Should().Be("-122,47,-121,48");
        row.StatusCode.Should().Be(200);
        row.Bytes.Should().Be(12);
        row.DurationMs.Should().BeGreaterThanOrEqualTo(0);
        JsonSerializer.Serialize(row, LayerUsageJsonContext.Default.LayerUsageRecord)
            .Should().NotContain("secret-value");
    }

    [UnitTest]
    public async Task InvokeAsync_WfsGetFeatureWithSamplerOn_RecordsLayerAndCaller()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        var middleware = new LayerUsageSamplingMiddleware(
            static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{\"features\":[]}"));
            },
            store,
            options,
            clock);
        var context = CreateHttpContext(
            "/wfs",
            "?SERVICE=WFS&REQUEST=GetFeature&TYPENAMES=honua:parcels&BBOX=-10,10,10,20",
            "bob");

        await middleware.InvokeAsync(context);

        var row = store.ListSince().Should().ContainSingle().Subject;
        row.Protocol.Should().Be("wfs");
        row.Operation.Should().Be("GetFeature");
        row.LayerIds.Should().Equal("honua:parcels");
        row.CallerId.Should().Be("bob");
        row.Bbox.Should().Be("-10,10,10,20");
        row.Bytes.Should().Be(15);
    }

    [UnitTest]
    public async Task InvokeAsync_AnonymousRequest_RecordsAnonymousCaller()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        var middleware = new LayerUsageSamplingMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            store,
            options,
            clock);
        var context = CreateHttpContext("/wms", "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels");

        await middleware.InvokeAsync(context);

        var row = store.ListSince().Should().ContainSingle().Subject;
        row.CallerId.Should().Be("anonymous");
    }

    [UnitTest]
    public async Task InvokeAsync_SamplerOff_WritesNothingAndDoesNotWrapBody()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        foreach (var cfg in new[]
                 {
                     new LayerUsageOptions { Enabled = false, SampleRate = 1.0 },
                     new LayerUsageOptions { Enabled = true, SampleRate = 0.0 }
                 })
        {
            var options = new StaticOptionsMonitor(cfg);
            var store = new InMemoryLayerUsageStore(options, clock);
            var context = CreateHttpContext("/wms", "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels", "alice");
            var originalBody = context.Response.Body;
            Stream? observedBody = null;
            var middleware = new LayerUsageSamplingMiddleware(
                ctx =>
                {
                    observedBody = ctx.Response.Body;
                    return Task.CompletedTask;
                },
                store,
                options,
                clock);

            await middleware.InvokeAsync(context);

            store.ListSince().Should().BeEmpty();
            observedBody.Should().BeSameAs(originalBody);
        }
    }

    [UnitTest]
    public void PruneExpired_DeletesRowsOlderThanRetention()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0, RetentionDays = 30 });
        var store = new InMemoryLayerUsageStore(options, clock);

        store.Record(MakeRecord(now.AddDays(-31), "old-layer"));
        store.Record(MakeRecord(now.AddDays(-5), "recent-layer"));

        var removed = store.PruneExpired(now);

        removed.Should().Be(1);
        store.ListSince().SelectMany(static r => r.LayerIds).Should().Equal("recent-layer");
    }

    [UnitTest]
    public void GetRollup_ReturnsCountsByLayerAndRespectsSince()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0, RetentionDays = 30 });
        var store = new InMemoryLayerUsageStore(options, clock);

        store.Record(MakeRecord(now.AddHours(-5), "parcels"));
        store.Record(MakeRecord(now.AddHours(-1), "parcels", "roads"));
        store.Record(MakeRecord(now.AddMinutes(-30), "parcels"));

        var all = store.GetRollup();
        all.TotalSampledRequests.Should().Be(3);
        all.Layers.Select(static l => (l.LayerId, l.RequestCount))
            .Should().Equal(("parcels", 3L), ("roads", 1L));

        var recent = store.GetRollup(now.AddHours(-2));
        recent.TotalSampledRequests.Should().Be(2);
        recent.Layers.Select(static l => (l.LayerId, l.RequestCount))
            .Should().Equal(("parcels", 2L), ("roads", 1L));
    }

    [UnitTest]
    public async Task HandleRollup_ReturnsJsonAndRejectsInvalidSince()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        store.Record(MakeRecord(now, "parcels"));

        var okContext = CreateHttpContext("/api/v1/admin/usage/layers", "");
        await LayerUsageEndpoints.HandleRollup(okContext.Request, store).ExecuteAsync(okContext);
        okContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        okContext.Response.Body.Position = 0;
        var rollup = await JsonSerializer.DeserializeAsync(
            okContext.Response.Body,
            LayerUsageJsonContext.Default.LayerUsageRollupResponse);
        rollup!.Layers.Should().ContainSingle(static l => l.LayerId == "parcels" && l.RequestCount == 1);

        var badContext = CreateHttpContext("/api/v1/admin/usage/layers", "?since=not-a-timestamp");
        await LayerUsageEndpoints.HandleRollup(badContext.Request, store).ExecuteAsync(badContext);
        badContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task HandleExport_StreamsNdjsonWithNoSniffHeader()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        store.Record(MakeRecord(now, "parcels"));

        var context = CreateHttpContext("/api/v1/admin/usage/layers/export", "");
        await LayerUsageEndpoints.HandleExport(context, store, CancellationToken.None);

        context.Response.ContentType.Should().Be("application/x-ndjson");
        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        context.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()).Trim();
        var record = JsonSerializer.Deserialize(body, LayerUsageJsonContext.Default.LayerUsageRecord);
        record!.LayerIds.Should().Equal("parcels");
    }

    [UnitTest]
    public void GetRollup_SameLayerIdAcrossServices_KeepsEntriesSeparate()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0, RetentionDays = 30 });
        var store = new InMemoryLayerUsageStore(options, clock);

        store.Record(MakeRecord(now.AddMinutes(-10), "0") with { Service = "svc-parcels", Bytes = 100 });
        store.Record(MakeRecord(now.AddMinutes(-5), "0") with { Service = "svc-parcels", Bytes = 50 });
        store.Record(MakeRecord(now.AddMinutes(-1), "0") with { Service = "svc-roads", Bytes = 200, StatusCode = 500 });

        var rollup = store.GetRollup();
        rollup.TotalSampledRequests.Should().Be(3);
        rollup.Layers.Select(static l => (l.Service, l.LayerId, l.RequestCount, l.ErrorCount, l.TotalBytes))
            .Should().Equal(
                ("svc-parcels", "0", 2L, 0L, 150L),
                ("svc-roads", "0", 1L, 1L, 200L));
    }

    [UnitTest]
    public async Task InvokeAsync_GeoServicesServiceLevelOperations_ExtractQueryLayersAndSkipUnscoped()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        var middleware = new LayerUsageSamplingMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            store,
            options,
            clock);

        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/MapServer/export", "?layers=show:0,1"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/query", "?layerDefs=%7B%222%22:%221=1%22%7D"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/MapServer/export", "?bbox=-1,0,1,2"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/MapServer/export", "?layers=hide:0"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/query", ""));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/3/query", ""));

        var rows = store.ListSince();
        rows.Should().HaveCount(3);
        rows.Select(static r => (r.Service, r.Operation, string.Join(",", r.LayerIds)))
            .Should().Equal(
                ("city", "export", "0,1"),
                ("city", "query", "2"),
                ("city", "query", "3"));
    }

    [UnitTest]
    public async Task InvokeAsync_WcsGetCoverage_ExtractsCoverageIdAndCoverage()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        var middleware = new LayerUsageSamplingMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            store,
            options,
            clock);

        await middleware.InvokeAsync(CreateHttpContext("/wcs", "?SERVICE=WCS&REQUEST=GetCoverage&COVERAGEID=dem_2026"));
        await middleware.InvokeAsync(CreateHttpContext("/wcs", "?SERVICE=WCS&REQUEST=GetCoverage&COVERAGE=ortho_a,ortho_b"));

        var rows = store.ListSince();
        rows.Should().HaveCount(2);
        rows[0].Protocol.Should().Be("wcs");
        rows[0].LayerIds.Should().Equal("dem_2026");
        rows[1].Protocol.Should().Be("wcs");
        rows[1].LayerIds.Should().Equal("ortho_a", "ortho_b");
    }

    [UnitTest]
    public async Task InvokeAsync_ApiKeyAndNamedOidcPrincipals_PreferStableIdentityOverDisplayName()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 });
        var store = new InMemoryLayerUsageStore(options, clock);
        var middleware = new LayerUsageSamplingMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            store,
            options,
            clock);

        var apiKeyContext = CreateHttpContext("/wms", "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels");
        apiKeyContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "admin"),
            new Claim("api_key_id", "key-42")
        ], "ApiKey"));
        var oidcContext = CreateHttpContext("/wms", "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels");
        oidcContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "Alice Display"),
            new Claim("sub", "oidc-sub-99")
        ], "Bearer"));

        await middleware.InvokeAsync(apiKeyContext);
        await middleware.InvokeAsync(oidcContext);

        store.ListSince().Select(static r => r.CallerId).Should().Equal("key-42", "oidc-sub-99");
    }

    private static LayerUsageRecord MakeRecord(DateTimeOffset timestamp, params string[] layers) => new()
    {
        Timestamp = timestamp,
        Protocol = "wms",
        Operation = "GetMap",
        LayerIds = layers,
        CallerId = "alice",
        StatusCode = StatusCodes.Status200OK,
        Bytes = 100,
        DurationMs = 12.5,
        Bbox = "-1,0,1,2"
    };
}
