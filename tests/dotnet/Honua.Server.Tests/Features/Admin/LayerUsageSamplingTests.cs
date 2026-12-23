// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageSamplingTests
{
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
    public async Task Middleware_SettingsCannotBeRead_StillServesTheRequest()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1 }, DateTimeOffset.UnixEpoch);
        usage.SettingsAreUnreadable = true;
        var served = false;
        var middleware = usage.CreateMiddleware(_ =>
        {
            served = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/3/query", ""));

        served.Should().BeTrue();
    }

    [UnitTest]
    public async Task InvokeAsync_WmsGetMapWithSamplerOn_RecordsLayerAndCaller()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var middleware = usage.CreateMiddleware(
            static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("png-map-data"));
            });
        var context = CreateHttpContext(
            "/wms",
            "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels,roads&BBOX=-122,47,-121,48&token=secret-value",
            "alice");

        await middleware.InvokeAsync(context);

        var rows = await usage.ReadRecordedAsync();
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
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var middleware = usage.CreateMiddleware(
            static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{\"features\":[]}"));
            });
        var context = CreateHttpContext(
            "/wfs",
            "?SERVICE=WFS&REQUEST=GetFeature&TYPENAMES=honua:parcels&BBOX=-10,10,10,20",
            "bob");

        await middleware.InvokeAsync(context);

        var row = (await usage.ReadRecordedAsync()).Should().ContainSingle().Subject;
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
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var middleware = usage.CreateMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            });
        var context = CreateHttpContext("/wms", "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels");

        await middleware.InvokeAsync(context);

        var row = (await usage.ReadRecordedAsync()).Should().ContainSingle().Subject;
        row.CallerId.Should().Be("anonymous");
    }

    [UnitTest]
    public async Task InvokeAsync_SamplerOff_WritesNothingAndDoesNotWrapBody()
    {
        foreach (var cfg in new[]
                 {
                     new LayerUsageOptions { Enabled = false, SampleRate = 1.0 },
                     new LayerUsageOptions { Enabled = true, SampleRate = 0.0 }
                 })
        {
            await using var usage = new LayerUsageHarness(cfg, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
            var context = CreateHttpContext("/wms", "?SERVICE=WMS&REQUEST=GetMap&LAYERS=parcels", "alice");
            var originalBody = context.Response.Body;
            Stream? observedBody = null;
            var middleware = usage.CreateMiddleware(
                ctx =>
                {
                    observedBody = ctx.Response.Body;
                    return Task.CompletedTask;
                });

            await middleware.InvokeAsync(context);

            (await usage.ReadRecordedAsync()).Should().BeEmpty();
            observedBody.Should().BeSameAs(originalBody);
        }
    }

    [UnitTest]
    public async Task Sweep_DeletesRowsOlderThanRetention()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0, RetentionDays = 30 }, now);

        usage.Recorder.Record(MakeRecord(now.AddDays(-31), "old-layer"));
        usage.Recorder.Record(MakeRecord(now.AddDays(-5), "recent-layer"));

        await usage.Recorder.FlushAsync(CancellationToken.None);
        await usage.SweepAsync();

        (await usage.ReadStoredAsync()).SelectMany(static r => r.LayerIds).Should().Equal("recent-layer");
    }

    [UnitTest]
    public async Task GetRollup_ReturnsCountsByLayerAndRespectsSince()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0, RetentionDays = 30 }, now);

        usage.Recorder.Record(MakeRecord(now.AddHours(-5), "parcels"));
        usage.Recorder.Record(MakeRecord(now.AddHours(-1), "parcels", "roads"));
        usage.Recorder.Record(MakeRecord(now.AddMinutes(-30), "parcels"));

        var all = await usage.GetRollupAsync();
        all.TotalSampledRequests.Should().Be(3);
        all.Layers.Select(static l => (l.LayerId, l.RequestCount))
            .Should().Equal(("parcels", 3L), ("roads", 1L));

        var recent = await usage.GetRollupAsync(now.AddHours(-2));
        recent.TotalSampledRequests.Should().Be(2);
        recent.Layers.Select(static l => (l.LayerId, l.RequestCount))
            .Should().Equal(("parcels", 2L), ("roads", 1L));
    }

    [UnitTest]
    public async Task HandleRollup_ReturnsJsonAndRejectsInvalidSince()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, now);
        usage.Recorder.Record(MakeRecord(now, "parcels"));

        var okContext = CreateHttpContext("/api/v1/admin/usage/layers", "");
        await usage.Recorder.FlushAsync(CancellationToken.None);
        var okResult = await LayerUsageEndpoints.HandleRollup(okContext.Request, usage.History, CancellationToken.None);
        await okResult.ExecuteAsync(okContext);
        okContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        okContext.Response.Body.Position = 0;
        var rollup = await JsonSerializer.DeserializeAsync(
            okContext.Response.Body,
            LayerUsageJsonContext.Default.LayerUsageRollupResponse);
        rollup!.Layers.Should().ContainSingle(static l => l.LayerId == "parcels" && l.RequestCount == 1);

        var badContext = CreateHttpContext("/api/v1/admin/usage/layers", "?since=not-a-timestamp");
        var badResult = await LayerUsageEndpoints.HandleRollup(badContext.Request, usage.History, CancellationToken.None);
        await badResult.ExecuteAsync(badContext);
        badContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task HandleExport_StreamsNdjsonWithNoSniffHeader()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, now);
        usage.Recorder.Record(MakeRecord(now, "parcels"));

        var context = CreateHttpContext("/api/v1/admin/usage/layers/export", "");
        await usage.Recorder.FlushAsync(CancellationToken.None);
        await LayerUsageEndpoints.HandleExport(context, usage.History, CancellationToken.None);

        context.Response.ContentType.Should().Be("application/x-ndjson");
        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        context.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()).Trim();
        var record = JsonSerializer.Deserialize(body, LayerUsageJsonContext.Default.LayerUsageRecord);
        record!.LayerIds.Should().Equal("parcels");
    }

    [UnitTest]
    public async Task GetRollup_SameLayerIdAcrossServices_KeepsEntriesSeparate()
    {
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0, RetentionDays = 30 }, now);

        usage.Recorder.Record(MakeRecord(now.AddMinutes(-10), "0") with { Service = "svc-parcels", Bytes = 100 });
        usage.Recorder.Record(MakeRecord(now.AddMinutes(-5), "0") with { Service = "svc-parcels", Bytes = 50 });
        usage.Recorder.Record(MakeRecord(now.AddMinutes(-1), "0") with { Service = "svc-roads", Bytes = 200, StatusCode = 500 });

        var rollup = await usage.GetRollupAsync();
        rollup.TotalSampledRequests.Should().Be(3);
        rollup.Layers.Select(static l => (l.Service, l.LayerId, l.RequestCount, l.ErrorCount, l.TotalBytes))
            .Should().Equal(
                ("svc-parcels", "0", 2L, 0L, 150L),
                ("svc-roads", "0", 1L, 1L, 200L));
    }

    [UnitTest]
    public async Task InvokeAsync_GeoServicesServiceLevelOperations_ExtractQueryLayersAndSkipUnscoped()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var middleware = usage.CreateMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            });

        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/MapServer/export", "?layers=show:0,1"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/query", "?layerDefs=%7B%222%22:%221=1%22%7D"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/MapServer/export", "?bbox=-1,0,1,2"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/MapServer/export", "?layers=hide:0"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/query", ""));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/query", "?layerDefs=%7B%22%5Cud800%22:1%7D"));
        await middleware.InvokeAsync(CreateHttpContext("/rest/services/city/FeatureServer/3/query", ""));

        var rows = await usage.ReadRecordedAsync();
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
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var middleware = usage.CreateMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            });

        await middleware.InvokeAsync(CreateHttpContext("/wcs", "?SERVICE=WCS&REQUEST=GetCoverage&COVERAGEID=dem_2026"));
        await middleware.InvokeAsync(CreateHttpContext("/wcs", "?SERVICE=WCS&REQUEST=GetCoverage&COVERAGE=ortho_a,ortho_b"));

        var rows = await usage.ReadRecordedAsync();
        rows.Should().HaveCount(2);
        rows[0].Protocol.Should().Be("wcs");
        rows[0].LayerIds.Should().Equal("dem_2026");
        rows[1].Protocol.Should().Be("wcs");
        rows[1].LayerIds.Should().Equal("ortho_a", "ortho_b");
    }

    [UnitTest]
    public async Task InvokeAsync_ApiKeyAndNamedOidcPrincipals_PreferStableIdentityOverDisplayName()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = true, SampleRate = 1.0 }, new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var middleware = usage.CreateMiddleware(
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            });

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

        (await usage.ReadRecordedAsync()).Select(static r => r.CallerId).Should().Equal("key-42", "oidc-sub-99");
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
