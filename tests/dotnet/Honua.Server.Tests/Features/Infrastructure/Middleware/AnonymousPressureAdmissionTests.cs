// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.RateLimiting;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

[Protocol(TestProtocols.TestQuality)]
public sealed class AnonymousPressureAdmissionTests
{
    [IntegrationTheory]
    [InlineData("GET", "/rest/services/test/FeatureServer/0/query")]
    [InlineData("HEAD", "/rest/services/test/FeatureServer/0/query")]
    [InlineData("GET", "/rest/services/test/FeatureServer/0/queryBins")]
    [InlineData("GET", "/rest/services/test/FeatureServer/0/queryH3")]
    [InlineData("GET", "/stac/search")]
    [InlineData("POST", "/stac/search")]
    [InlineData("GET", "/ogc/maps/map")]
    [InlineData("GET", "/ogc/maps/collections/test/styles/default/map")]
    [InlineData("POST", "/rest/services/test/FeatureServer/0/applyEdits")]
    [InlineData("GET", "/odata/Features?$filter=id%20gt%200")]
    [InlineData("GET", "/ogc/features/collections/test/items")]
    [InlineData("GET", "/odata/Layers(1)/Features?$filter=id%20gt%200")]
    [InlineData("GET", "/odata/Layers(1)/Features/$count")]
    [InlineData("GET", "/stac/collections/test/items")]
    [InlineData("GET", "/stac/collections/test/items/item-1")]
    [InlineData("GET", "/ogc/records/collections/test/items")]
    [InlineData("GET", "/ogc/records/collections/test/items/record-1")]
    [InlineData("GET", "/ogc/records/collections/test/items/api")]
    [InlineData("GET", "/ogc/services/test/wmts?SERVICE=WMTS&REQUEST=GetFeatureInfo")]
    [InlineData("POST", "/rest/services/test/FeatureServer/createReplica")]
    [InlineData("POST", "/rest/services/test/FeatureServer/extractChanges")]
    [InlineData("POST", "/rest/services/test/FeatureServer/synchronizeReplica")]
    [InlineData("POST", "/rest/services/test/FeatureServer/0/1/addAttachment")]
    [InlineData("GET", "/sta/v1.1/Observations?$expand=Datastream")]
    [InlineData("GET", "/sta/v1.1/Datastreams(1)/Observations")]
    [InlineData("POST", "/sta/v1.1/Observations")]
    [InlineData("GET", "/sta/v1.1/ObservationsStream")]
    [InlineData("POST", "/rest/services/Utilities/Geometry/GeometryServer/densify")]
    [InlineData("GET", "/rest/services/Utilities/Geometry/GeometryServer/convexHull")]
    [InlineData("POST", "/rest/services/Utilities/Geometry/GeometryServer/relation")]
    [InlineData("POST", "/rest/services/Utilities/Geometry/GeometryServer/fromGeoCoordinateString")]
    [InlineData("POST", "/rest/services/Utilities/Geometry/GeometryServer/buffer")]
    [InlineData("POST", "/ogc/features/collections/test/aggregate")]
    [InlineData("POST", "/ogc/features/query")]
    [InlineData("POST", "/api/v1/routing/route")]
    [InlineData("POST", "/api/v1/routing/travel-time-areas")]
    [InlineData("GET", "/ogc/features/collections/test/h3")]
    [InlineData("POST", "/ogc/features/collections/test/spatial-join")]
    [InlineData("POST", "/ogc/features/collections/test/buffer-aggregate")]
    [InlineData("GET", "/rest/services/test/VectorTileServer/tile/8/90/40.pbf")]
    [InlineData("GET", "/rest/services/test/MapServer/tile/8/90/40")]
    [InlineData("GET", "/rest/services/test/MapServer/WMTS/tile/1.0.0/test/default/default028mm/8/90/40.png")]
    [InlineData("GET", "/ogc/services/test/wmts?SERVICE=WMTS&REQUEST=GetTile")]
    [InlineData("GET", "/ogc/tiles/collections/test/tiles/WebMercatorQuad/8/90/40")]
    [InlineData("GET", "/ogc/tiles/tiles/WebMercatorQuad/8/90/40")]
    [InlineData("GET", "/ogc/tiles/tiles/WebMercatorQuad/8/+90/+40")]
    [InlineData("GET", "/tiles/1/8/40/90.mvt")]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_AnonymousWorkUnderPressure_ReturnsRetryWithoutReachingDatabase(string method, string path)
    {
        var gate = PressuredGate();
        await using var app = await StartAsync(gate);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await app.GetTestClient().SendAsync(request);

        response.Headers.Contains("X-Database-Reached").Should().BeFalse();
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        response.Headers.RetryAfter.Should().NotBeNull();
    }

    [IntegrationTheory]
    [InlineData("/healthz/live")]
    [InlineData("/ogc/maps")]
    [InlineData("/ogc/maps/conformance")]
    [InlineData("/ogc/maps/openapi.json")]
    [InlineData("/ogc/maps/collections/test")]
    [InlineData("/ogc/maps/collections/test/map/tiles")]
    [InlineData("/ogc/tiles/collections/test/tiles/WebMercatorQuad")]
    [InlineData("/ogc/tiles/tileMatrixSets/WebMercatorQuad")]
    [InlineData("/ogc/tiles/collections/123")]
    [InlineData("/tiles/1/tile.json")]
    [InlineData("/rest/services/test/VectorTileServer")]
    [InlineData("/ogc/services/test/wmts?SERVICE=WMTS&REQUEST=GetCapabilities")]
    [InlineData("/odata/Layers")]
    [InlineData("/ogc/records/collections")]
    [InlineData("/ogc/features/collections/test/agents")]
    [InlineData("/stac/collections/test")]
    [InlineData("/sta/v1.1")]
    [InlineData("/rest/services/test/FeatureServer/0/1/attachments")]
    [InlineData("/rest/services/test/FeatureServer")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer")]
    [InlineData("/api/v1/admin/auth/providers/entra/authorize-url")]
    [InlineData("/api/v1/routing")]
    [InlineData("/edr/collections/test/position")]
    [InlineData("/edr/collections/test/cube")]
    [InlineData("/elevation/test/value")]
    [InlineData("/elevation/test/viewshed")]
    [InlineData("/static/test/0,0,5/600x400.png")]
    [InlineData("/rest/services/test/GeocodeServer/findAddressCandidates")]
    [InlineData("/ogc/styles")]
    [InlineData("/ogc/styles/night")]
    [InlineData("/rest/services/test/VersionManagementServer/versions")]
    [InlineData("/rest/services/test/SceneServer/layers/0")]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_InexpensiveRouteUnderPressure_RemainsAvailable(string path)
    {
        await using var app = await StartAsync(PressuredGate());
        using var response = await app.GetTestClient().GetAsync(path);

        response.Headers.Contains("X-Database-Reached").Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_WfsBodyOverridesCapabilitiesQuery_ShedsAnonymousWork()
    {
        await using var app = await StartAsync(PressuredGate());
        using var request = new HttpRequestMessage(HttpMethod.Post, "/wfs?request=GetCapabilities")
        {
            Content = new StringContent("<wfs:GetFeature xmlns:wfs=\"http://www.opengis.net/wfs/2.0\"/>",
                System.Text.Encoding.UTF8, "application/xml")
        };
        using var response = await app.GetTestClient().SendAsync(request);

        response.Headers.Contains("X-Database-Reached").Should().BeFalse();
        response.Headers.Contains("Honua-Retryable").Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData("/rest/services/test/FeatureServer/0/query")]
    [InlineData("/rest/services/test/VectorTileServer/tile/8/90/40.pbf")]
    [InlineData("/ogc/tiles/collections/test/tiles/WebMercatorQuad/8/90/40")]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_SignedInWorkUnderPressure_RemainsAvailable(string path)
    {
        await using var app = await StartAsync(PressuredGate());
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Test-Authenticated", "yes");
        using var response = await app.GetTestClient().SendAsync(request);

        response.Headers.Contains("X-Database-Reached").Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_PressureClears_AnonymousWorkRecoversDespiteEarlierTimeouts()
    {
        var gate = PressuredGate();
        await using var app = await StartAsync(gate);
        var client = app.GetTestClient();
        using var denied = await client.GetAsync("/rest/services/test/FeatureServer/0/query");
        denied.Headers.Contains("X-Database-Reached").Should().BeFalse();
        gate.GetPressure().Returns(new DatabaseAdmissionPressure(1, 10, 0, 0, 20));

        using var recovered = await client.GetAsync("/rest/services/test/FeatureServer/0/query");
        recovered.Headers.Contains("X-Database-Reached").Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_QueueAsLongAsTheLimit_ShedsAnonymousWork()
    {
        var gate = PressuredGate();
        gate.GetPressure().Returns(new DatabaseAdmissionPressure(10, 10, 10, 0, 0));
        await using var app = await StartAsync(gate);
        using var response = await app.GetTestClient().GetAsync("/rest/services/test/FeatureServer/0/query");

        response.Headers.Contains("X-Database-Reached").Should().BeFalse();
    }

    // A short queue at a busy gate is a burst that waits milliseconds; shedding it turned a
    // 50-user anonymous load into 43% 503s (release-phase load run on candidate 532565b).
    // An empty queue with a high wait average is a stale reading from an earlier flood.
    [IntegrationTheory]
    [InlineData(10, 3, 20)]
    [InlineData(9, 0, 0)]
    [InlineData(10, 9, 249)]
    [InlineData(7, 1, 300)]
    [InlineData(8, 0, 800)]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_BusyGateWithoutQueuePain_AdmitsAnonymousWork(int inFlight, int queued, double queueWaitMs)
    {
        var gate = PressuredGate();
        gate.GetPressure().Returns(new DatabaseAdmissionPressure(inFlight, 10, queued, queueWaitMs, 0));
        await using var app = await StartAsync(gate);
        using var response = await app.GetTestClient().GetAsync("/rest/services/test/FeatureServer/0/query");

        response.Headers.Contains("X-Database-Reached").Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_OperatorSwitchOff_QueuesPressuredAnonymousWork()
    {
        var limits = new Honua.Core.Configuration.LimitsOptions();
        limits.Connections.AnonymousPressureAdmissionEnabled = false;
        await using var app = await StartAsync(PressuredGate(), limits);
        using var response = await app.GetTestClient().GetAsync("/rest/services/test/FeatureServer/0/query");

        response.Headers.Contains("X-Database-Reached").Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_OperatorSwitchOnExplicitly_RefusesPressuredAnonymousWork()
    {
        var limits = new Honua.Core.Configuration.LimitsOptions();
        limits.Connections.AnonymousPressureAdmissionEnabled = true;
        await using var app = await StartAsync(PressuredGate(), limits);
        using var response = await app.GetTestClient().GetAsync("/rest/services/test/FeatureServer/0/query");

        response.Headers.Contains("X-Database-Reached").Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_GateReportingNoLimit_AdmitsAnonymousWork()
    {
        var gate = PressuredGate();
        gate.GetPressure().Returns(default(DatabaseAdmissionPressure));
        await using var app = await StartAsync(gate);
        using var response = await app.GetTestClient().GetAsync("/rest/services/test/FeatureServer/0/query");

        response.Headers.Contains("X-Database-Reached").Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Infrastructure)]
    public async Task InvokeAsync_RefusedAnonymousWork_SpreadsRetryAfterOverOneToThreeSeconds()
    {
        await using var app = await StartAsync(PressuredGate());
        var client = app.GetTestClient();
        var delays = new HashSet<double>();
        for (var i = 0; i < 60; i++)
        {
            using var response = await client.GetAsync("/rest/services/test/FeatureServer/0/query");
            delays.Add(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        }

        delays.Should().BeSubsetOf([1d, 2d, 3d]);
        delays.Should().HaveCountGreaterThan(1, "60 refusals at one fixed delay would retry as one wave");
    }

    private static IRuntimeTunableAdmissionGate PressuredGate()
    {
        var gate = Substitute.For<IRuntimeTunableAdmissionGate>();
        gate.GetPressure().Returns(new DatabaseAdmissionPressure(8, 10, 1, 250, 0));
        return gate;
    }

    private static async Task<WebApplication> StartAsync(
        IRuntimeTunableAdmissionGate gate, Honua.Core.Configuration.LimitsOptions? limits = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(gate);
        if (limits is not null)
        {
            builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(limits));
        }
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey("Test-Authenticated"))
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            }
            await next(context);
        });
        app.UseMiddleware<AnonymousPressureAdmissionMiddleware>();
        app.Run(context =>
        {
            context.Response.Headers["X-Database-Reached"] = "true";
            return context.Response.WriteAsync("available");
        });
        await app.StartAsync();
        return app;
    }
}
