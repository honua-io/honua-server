// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Infrastructure.Events.Outbox;
using Honua.Infrastructure.Monitoring;
using Honua.Migration;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Capabilities;
using Honua.Server.Features.Streaming.Conformance;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Startup;

[Collection("Database")]
[Protocol(TestProtocols.Health)]
[Operation(Operations.ReadinessCheck)]
public sealed class ServerSurfacePlaneTests
{
    private static readonly string[] AdminOnlyRoutePrefixes =
    [
        "/api/v{version:apiVersion}/admin", "/api/v1/admin",
        "/api/v{version:apiVersion}/console", "/api/v1/console",
        "/admin/", "/rest/admin/", "/mcp", "/.well-known/oauth-protected-resource/mcp",
        "/scim/", "/saml", "/monitoring", "/metrics", "/v1/spec", "/healthz/metrics",
        "/api/v{version:apiVersion}/operations", "/api/v{version:apiVersion}/operate",
        "/api/v{version:apiVersion}/agent", "/api/v{version:apiVersion}/metrics",
    ];

    private static readonly Type[] AdminOnlyHostedServiceTypes =
    [
        typeof(DeployWorkflowReconcilerBackgroundService),
        typeof(MetadataReleaseReconcilerBackgroundService),
        typeof(CoordinatedReleaseReconcilerBackgroundService),
        typeof(WorkflowOperationBackstopSweepService),
        typeof(MigrationBatchBackgroundService),
        typeof(TileCacheWarmingHostedService),
        typeof(TileCacheExpiryHostedService),
        typeof(ExecutionJobReconcilerBackgroundService),
        typeof(OutboxDispatcherBackgroundService),
        typeof(EditedLayerExtentRefreshService),
        typeof(FeatureStreamConformanceSweepService),
    ];

    [IntegrationTest]
    [Endpoint("GET /healthz/ready")]
    public async Task SurfacePlane_DefaultAll_PreservesPublicAndAdminRoutes()
    {
        await using var fixture = CreatePlaneFixture(plane: null);
        await fixture.InitializeAsync();
        var client = fixture.Client;

        (await client.GetAsync("/healthz/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/healthz/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/rest/services")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/ogc/features")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/admin/capabilities")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/admin/auth/config")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/admin/openapi.json")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/scim/v2/ServiceProviderConfig")).StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/metrics")).StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/console/session")).StatusCode.Should().NotBe(HttpStatusCode.NotFound);

        using var mcpInit = BuildMcpInitializeRequest();
        (await client.SendAsync(mcpInit)).StatusCode.Should().NotBe(HttpStatusCode.NotFound);

        await AssertTransportAvailableAsync(client, "geoservices-rest");
        await AssertTransportAvailableAsync(client, "mcp");
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/ready")]
    public async Task SurfacePlane_Public_ServesPublicSurfaceAndOmitsAllAdminConsoleMcpScimRoutes()
    {
        await using var fixture = CreatePlaneFixture("Public");
        await fixture.InitializeAsync();
        var client = fixture.Client;

        await AssertPublicRoutesActiveAsync(client);
        await AssertAdminRoutesNotFoundAsync(client);
        AssertNoAdminRouteRegistered(fixture.Services);
        AssertRasterServingRoutesRegistered(fixture.Services);
        await AssertReadOnlyStartupPostureAsync(fixture.Services);
        AssertPublicPlaneCapabilities(fixture.Services);

        await AssertTransportAvailableAsync(client, "geoservices-rest");
        await AssertTransportAvailableAsync(client, "ogc-http");
        await AssertTransportAvailableAsync(client, "tiles");
        await AssertTransportUnavailableAsync(client, "mcp");

        var docsHtml = await client.GetStringAsync("/docs");
        docsHtml.Should().Contain("\"openapi.json\"");
        docsHtml.Should().NotContain("api/v1/admin/openapi.json");
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/ready")]
    public async Task SurfacePlane_Admin_ServesAdminConsoleMcpScimAndOmitsPublicRoutes()
    {
        await using var fixture = CreatePlaneFixture("Admin");
        await fixture.InitializeAsync();
        var client = fixture.Client;

        (await client.GetAsync("/healthz/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/healthz/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/admin/capabilities")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/admin/auth/config")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/admin/openapi.json")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/console/session")).StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/scim/v2/ServiceProviderConfig")).StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/metrics")).StatusCode.Should().NotBe(HttpStatusCode.NotFound);

        using var mcpInit = BuildMcpInitializeRequest();
        (await client.SendAsync(mcpInit)).StatusCode.Should().NotBe(HttpStatusCode.NotFound);

        await AssertPublicRoutesNotFoundAsync(client);
        AssertRasterServingRoutesAbsent(fixture.Services);
        AssertAdminPlaneCapabilities(fixture.Services);
        await AssertTransportAvailableAsync(client, "mcp");
        await AssertTransportUnavailableAsync(client, "geoservices-rest");
        await AssertTransportUnavailableAsync(client, "ogc-http");
        await AssertTransportUnavailableAsync(client, "tiles");
        await AssertTransportUnavailableAsync(client, "qgis");

        var docsHtml = await client.GetStringAsync("/docs");
        docsHtml.Should().Contain("api/v1/admin/openapi.json");
        docsHtml.Should().NotContain("ogc/tiles/openapi.json");
    }

    [UnitTest]
    public void SurfacePlane_InvalidValue_FailsStartupAndConfigurationValidation()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServerSurfacePlaneOptions.ConfigurationKey] = "Bogus",
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=honua_ro",
            })
            .Build();

        var errors = ConfigurationValidationService.ValidateConfiguration(
            config,
            NullLogger.Instance,
            isDevelopment: false,
            isTest: false);

        errors.Should().Contain(message =>
            message.Contains("Server:SurfacePlane", StringComparison.Ordinal)
            && message.Contains("All, Public, Admin", StringComparison.Ordinal));

        var act = () =>
        {
            using var host = new TestWebApplicationFactory()
                .WithWebHostBuilder(builder =>
                    builder.UseSetting(ServerSurfacePlaneOptions.ConfigurationKey, "Bogus"));
            _ = host.CreateClient();
        };

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Server:SurfacePlane*All, Public, Admin*");
    }

    [UnitTest]
    public void ValidateConfiguration_PublicPlaneInProduction_DoesNotRequireAdminPassword()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServerSurfacePlaneOptions.ConfigurationKey] = "Public",
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=honua_ro",
                ["FileStorage:LocalStorage:BasePath"] = "/var/lib/honua/storage",
                ["Security:AllowedHosts:0"] = "maps.example.com",
            })
            .Build();

        var errors = ConfigurationValidationService.ValidateConfiguration(
            config,
            NullLogger.Instance,
            isDevelopment: false,
            isTest: false);

        errors.Should().NotContain(message => message.Contains("HONUA_ADMIN_PASSWORD", StringComparison.Ordinal));
    }

    private static WebAppFixture CreatePlaneFixture(string? plane)
    {
        return new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("ServeApiDocs", "true");
            if (plane is not null)
            {
                builder.UseSetting(ServerSurfacePlaneOptions.ConfigurationKey, plane);
            }

            builder.UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            });
        });
    }

    private static async Task AssertPublicRoutesActiveAsync(HttpClient client)
    {
        (await client.GetAsync("/healthz/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/healthz/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/rest/services")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/ogc/features")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/stac")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/odata")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/open-data/datasets")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static readonly string[] AdminGetPaths =
    [
        "/api/v1/admin/capabilities", "/api/v1/admin/version", "/api/v1/admin/config",
        "/api/v1/admin/openapi.json", "/api/v1/admin/auth/config", "/api/v1/admin/connections/conn-1/layers",
        "/api/v1/admin/cloud-rasters", "/api/v1/admin/zarr-stores",
        "/admin/auth/callback", "/api/v1/console/session", "/api/v1/console/content",
        "/api/v1/console/share/link/test-token", "/scim/v2/ServiceProviderConfig", "/scim/v2/Users",
        "/saml/metadata", "/api/v1/operations", "/api/v1/operate/status",
        "/healthz/metrics", "/metrics", "/api/v1/metrics/health", "/monitoring/health/production",
        "/admin/services/demo.FeatureServer", "/rest/admin/demo.FeatureServer",
        "/.well-known/oauth-protected-resource/mcp",
    ];

    private static async Task AssertAdminRoutesNotFoundAsync(HttpClient client)
    {
        foreach (var path in AdminGetPaths)
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(
                HttpStatusCode.NotFound,
                $"Public plane must never register admin/operator route '{path}'");
        }

        using var mcpInit = BuildMcpInitializeRequest();
        (await client.SendAsync(mcpInit)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var specValidate = new StringContent("{}", Encoding.UTF8, "application/json");
        (await client.PostAsync("/v1/spec/validate", specValidate)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task AssertPublicRoutesNotFoundAsync(HttpClient client)
    {
        string[] publicPaths =
        [
            "/rest/services",
            "/ogc/features",
            "/ogc/tiles",
            "/stac",
            "/odata",
            "/wfs?service=WFS&request=GetCapabilities",
            "/tiles/1/tile.json",
            "/api/styles/demo.json",
            "/api/styles/glyphs/Arial/0-255.pbf",
            "/api/v1/published/demo",
            "/api/v1/open-data/datasets",
        ];

        foreach (var path in publicPaths)
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(
                HttpStatusCode.NotFound,
                $"Admin plane must not register public route '{path}'");
        }
    }

    private static void AssertRasterServingRoutesRegistered(IServiceProvider services)
    {
        var routes = GetRegisteredRoutePatterns(services);
        routes.Should().Contain(p => p.Contains("/cloud-rasters/{id:long}/tiles/", StringComparison.OrdinalIgnoreCase));
        routes.Should().Contain(p => p.Contains("/datacubes/{layerId:int}/tiles/", StringComparison.OrdinalIgnoreCase));
        routes.Should().Contain(p => p.Contains("/raster/colormaps", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertRasterServingRoutesAbsent(IServiceProvider services)
    {
        var routes = GetRegisteredRoutePatterns(services);
        routes.Should().NotContain(p => p.Contains("/cloud-rasters/{id:long}/tiles/", StringComparison.OrdinalIgnoreCase));
        routes.Should().NotContain(p => p.Contains("/datacubes/{layerId:int}/tiles/", StringComparison.OrdinalIgnoreCase));
        routes.Should().NotContain(p => p.Contains("/raster/colormaps", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertPublicPlaneCapabilities(IServiceProvider services)
    {
        var snapshot = services.GetRequiredService<CapabilityManifestOptionsSnapshot>();
        snapshot.IsCapabilityEnabledByProtocols("scene.catalog").Should().BeTrue();
        snapshot.IsCapabilityEnabledByProtocols("scene.bim-ingest").Should().BeFalse();
        snapshot.IsCapabilityEnabledByProtocols("scene.pointcloud-ingest").Should().BeFalse();
    }

    private static void AssertAdminPlaneCapabilities(IServiceProvider services)
    {
        var snapshot = services.GetRequiredService<CapabilityManifestOptionsSnapshot>();
        snapshot.IsCapabilityEnabledByProtocols("scene.catalog").Should().BeFalse();
        snapshot.IsCapabilityEnabledByProtocols("scene.bim-ingest").Should().BeTrue();
        snapshot.IsCapabilityEnabledByProtocols("scene.pointcloud-ingest").Should().BeTrue();
    }

    private static string[] GetRegisteredRoutePatterns(IServiceProvider services)
        => services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => "/" + (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/'))
            .ToArray();

    private static void AssertNoAdminRouteRegistered(IServiceProvider services)
    {
        var leaked = GetRegisteredRoutePatterns(services)
            .Where(pattern => AdminOnlyRoutePrefixes.Any(prefix =>
                pattern.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        leaked.Should().BeEmpty("Public plane route table must not contain any admin, Console, MCP, SCIM, or operator route");
    }

    private static async Task AssertReadOnlyStartupPostureAsync(IServiceProvider services)
    {
        services.GetRequiredService<ServerSurfacePlaneSelection>().IsPublicOnly.Should().BeTrue();
        services.GetRequiredService<MigrationState>().Status.Should().Be(MigrationLifecycleStatus.Skipped);

        var hostedServiceTypes = services.GetServices<IHostedService>()
            .Select(service => service.GetType())
            .ToHashSet();

        foreach (var adminLoopType in AdminOnlyHostedServiceTypes)
        {
            hostedServiceTypes.Should().NotContain(
                adminLoopType,
                $"Public plane must not host admin write/reconciliation loop {adminLoopType.Name}");
        }

        var health = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        health.Entries.Should().NotContainKey("feature-change-outbox");
    }

    private static async Task AssertTransportAvailableAsync(HttpClient client, string transportId)
    {
        var available = await ReadTransportAvailabilityAsync(client, transportId);
        available.Should().BeTrue($"transport '{transportId}' should be available on this surface plane");
    }

    private static async Task AssertTransportUnavailableAsync(HttpClient client, string transportId)
    {
        var available = await ReadTransportAvailabilityAsync(client, transportId);
        available.Should().BeFalse($"transport '{transportId}' should be disabled on this surface plane");
    }

    private static async Task<bool> ReadTransportAvailabilityAsync(HttpClient client, string transportId)
    {
        using var response = await client.GetAsync("/api/v1/capabilities/manifest");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = document.RootElement
            .GetProperty("transports")
            .GetProperty("items");

        var transport = items.EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("id").GetString(), transportId, StringComparison.Ordinal));

        return transport.GetProperty("available").GetBoolean();
    }

    private static HttpRequestMessage BuildMcpInitializeRequest()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"plane-test","version":"1.0.0"}}}""",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return request;
    }
}
