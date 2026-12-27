// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Observability;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageProtocolCoverageTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task InvokeAsync_ImageServerResolvedLayer_RecordsSample()
    {
        await using var usage = new LayerUsageHarness(EnabledOptions(), FixedTime);
        var middleware = usage.CreateMiddleware(static async ctx =>
        {
            LayerUsageContext.Record(ctx, new LayerUsageObservation("geoservices", "exportImage", ["0"])
            {
                Service = "elevation",
                Bbox = "-122,47,-121,48"
            });
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.Body.WriteAsync("png"u8.ToArray());
        });

        var context = CreateContext(HttpMethods.Get, "/rest/services/elevation/ImageServer/exportImage", "?bbox=-122,47,-121,48");
        await middleware.InvokeAsync(context);

        var row = (await usage.ReadRecordedAsync()).Should().ContainSingle().Subject;
        row.Protocol.Should().Be("geoservices");
        row.Operation.Should().Be("exportImage");
        row.Service.Should().Be("elevation");
        row.LayerIds.Should().Equal("0");
        row.Bbox.Should().Be("-122,47,-121,48");
        row.Bytes.Should().Be(3);
    }

    [UnitTest]
    public async Task InvokeAsync_WmtsRestfulPathWithoutQueryString_RecordsSample()
    {
        await using var usage = new LayerUsageHarness(EnabledOptions(), FixedTime);
        var publication = new MetadataV2Layer { ServiceLocalId = "parcels", LayerIndex = 0 };
        var service = new MetadataV2Service { PublicName = "city" };
        var middleware = usage.CreateMiddleware(ctx =>
        {
            LayerUsageContext.RecordPublication(ctx, service, publication);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var context = CreateContext(
            HttpMethods.Get,
            "/services/city/wmts/1.0.0/parcels/default/WebMercatorQuad/1/2/3.png",
            "");
        await middleware.InvokeAsync(context);

        var row = (await usage.ReadRecordedAsync()).Should().ContainSingle().Subject;
        row.Protocol.Should().Be("wmts");
        row.Service.Should().Be("city");
        row.LayerIds.Should().Equal("parcels");
    }

    [UnitTest]
    public async Task InvokeAsync_WfsPostBodyWithoutQueryString_RecordsSample()
    {
        await using var usage = new LayerUsageHarness(EnabledOptions(), FixedTime);
        var middleware = usage.CreateMiddleware(static async ctx =>
        {
            LayerUsageContext.Record(ctx, new LayerUsageObservation("wfs", "GetFeature", ["honua:roads"]));
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.Body.WriteAsync("<FeatureCollection/>"u8.ToArray());
        });

        var context = CreateContext(HttpMethods.Post, "/wfs", "");
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("<wfs:GetFeature/>"));
        await middleware.InvokeAsync(context);

        var row = (await usage.ReadRecordedAsync()).Should().ContainSingle().Subject;
        row.Protocol.Should().Be("wfs");
        row.Operation.Should().Be("GetFeature");
        row.LayerIds.Should().Equal("honua:roads");
        row.Bytes.Should().Be(20);
    }

    [UnitTest]
    public async Task InvokeAsync_MapServerRequestWithoutLayerParam_RecordsResolvedLayers()
    {
        await using var usage = new LayerUsageHarness(EnabledOptions(), FixedTime);
        var service = new MetadataV2Service { PublicName = "city" };
        MetadataV2Layer[] publications =
        [
            new MetadataV2Layer { LayerIndex = 0 },
            new MetadataV2Layer { LayerIndex = 2 }
        ];
        var middleware = usage.CreateMiddleware(ctx =>
        {
            LayerUsageContext.RecordPublications(ctx, service, publications);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var context = CreateContext(HttpMethods.Get, "/rest/services/city/MapServer/export", "?bbox=-122,47,-121,48");
        await middleware.InvokeAsync(context);

        var row = (await usage.ReadRecordedAsync()).Should().ContainSingle().Subject;
        row.Protocol.Should().Be("geoservices");
        row.Operation.Should().Be("export");
        row.Service.Should().Be("city");
        row.LayerIds.Should().BeEquivalentTo(["0", "2"]);
        row.Bbox.Should().Be("-122,47,-121,48");
    }

    [UnitTest]
    public async Task InvokeAsync_SamplerOff_IgnoresPostResolutionRecord()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions { Enabled = false, SampleRate = 1.0 }, FixedTime);
        var context = CreateContext(HttpMethods.Post, "/wfs", "");
        var originalBody = context.Response.Body;
        Stream? seenBody = null;
        var middleware = usage.CreateMiddleware(ctx =>
        {
            seenBody = ctx.Response.Body;
            LayerUsageContext.Record(ctx, new LayerUsageObservation("wfs", "GetFeature", ["honua:parcels"]));
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        (await usage.ReadRecordedAsync()).Should().BeEmpty();
        seenBody.Should().BeSameAs(originalBody);
    }

    [UnitTest]
    public void CouldServePublishedLayers_ExcludesNonLayerUtilityRoutes()
    {
        LayerUsageRequestExtractor.CouldServePublishedLayers("/healthz").Should().BeFalse();
        LayerUsageRequestExtractor.CouldServePublishedLayers("/api/v1/admin/settings").Should().BeFalse();
        LayerUsageRequestExtractor.CouldServePublishedLayers("/services/city/wmts/1.0.0/parcels/default/tms/0/0/0.png").Should().BeTrue();
        LayerUsageRequestExtractor.CouldServePublishedLayers("/rest/services/elevation/ImageServer/exportImage").Should().BeTrue();
        LayerUsageRequestExtractor.CouldServePublishedLayers("/wfs").Should().BeTrue();
    }

    private static LayerUsageOptions EnabledOptions() => new() { Enabled = true, SampleRate = 1.0 };

    private static DefaultHttpContext CreateContext(string method, string path, string query)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "TestAuth"));
        return context;
    }
}
