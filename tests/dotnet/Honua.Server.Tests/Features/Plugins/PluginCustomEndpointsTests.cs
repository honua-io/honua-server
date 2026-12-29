// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Plugins;
using Honua.Plugins.Abstractions;
using Honua.Sample.UtilityValidationPlugin;
using Honua.Server.Features.Plugins;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Plugins;

[Protocol(TestProtocols.Admin)]
public sealed class PluginCustomEndpointsTests
{
    private const string Route = "/plugins/utility/status";

    private static TestServer CreateServer(
        HonuaEdition edition,
        bool enabled = true,
        CancellationProbe? cancellationProbe = null)
    {
        var host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddLogging();
                        var tenantContext = Substitute.For<ITenantContext>();
                        tenantContext.TenantId.Returns("tenant-alpha");
                        services.AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(edition));
                        services.AddSingleton<IAuditLog, NullAuditLog>();
                        services.AddSingleton(tenantContext);
                        services.AddSingleton(cancellationProbe ?? new CancellationProbe());
                        services.AddSingleton<CapturedRequestProbe>();

                        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?>
                            {
                                ["Plugins:Enabled"] = enabled ? "true" : "false",
                            })
                            .Build();
                        services.AddHonuaHeadRequestSupport();
                        services.AddHonuaPlugins(configuration, p =>
                        {
                            p.Add<UtilityStatusEndpointPlugin>();
                            p.Add<SplitGetEndpointPlugin>();
                            p.Add<SplitHeadEndpointPlugin>();
                            p.Add<HeadOnlyEndpointPlugin>();
                            p.Add<HeadOnlyPostEndpointPlugin>();
                            p.Add<AuthorizedEndpointPlugin>();
                            p.Add<AuthorizedHeadOnlyEndpointPlugin>();
                            p.Add<CancellableEndpointPlugin>();
                            p.Add<HeaderInspectEndpointPlugin>();
                            p.Add<ThrowingEndpointPlugin>();
                            p.Add<NullResponseEndpointPlugin>();
                        });
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseHonuaHeadRequestMethod();
                        app.UseHonuaHeadRequestGetSemantics();
                        app.UseEndpoints(endpoints => endpoints.MapHonuaPluginEndpoints());
                    });
            })
            .Build();

        host.Start();
        return host.GetTestServer();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /plugins/utility/status")]
    public async Task CustomEndpoint_ReturnsPluginResponse_WhenEntitled()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("utility-status-endpoint");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /plugins/utility/status")]
    public async Task CustomEndpoint_NotFound_WhenUnlicensed()
    {
        using var server = CreateServer(HonuaEdition.Community);
        using var client = server.CreateClient();

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "plugin-contributed routes are gated behind the Enterprise plugin.sdk entitlement");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /plugins/utility/status")]
    public async Task CustomEndpoint_NotFound_WhenKillSwitchDisabled()
    {
        using var server = CreateServer(HonuaEdition.Enterprise, enabled: false);
        using var client = server.CreateClient();

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the operator kill-switch (Plugins:Enabled=false) disables contributed routes");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("HEAD /plugins/split")]
    public async Task CustomEndpoint_SeparateExplicitHeadRoute_SelectsHeadPlugin()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Head, "/plugins/split");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /plugins/split")]
    public async Task CustomEndpoint_SeparateExplicitHeadRoute_DoesNotCaptureGet()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();

        using var response = await client.GetAsync("/plugins/split");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("split-get");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /plugins/head-only")]
    public async Task CustomEndpoint_HeadOnlyRoute_GetReturns405WithDeclaredAllowHeader()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();

        using var response = await client.GetAsync("/plugins/head-only");

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.Should().BeEquivalentTo("HEAD", "POST");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /plugins/head-only")]
    [Endpoint("PATCH /plugins/head-only")]
    [Endpoint("DELETE /plugins/head-only")]
    public async Task CustomEndpoint_HeadOnlyRoute_UnsupportedMethodsDoNotAdvertiseSyntheticGet()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();

        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, "/plugins/head-only");
            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
            response.Content.Headers.Allow.Should().BeEquivalentTo("HEAD", "POST");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("HEAD /plugins/head-only")]
    [Endpoint("POST /plugins/head-only")]
    public void CustomEndpoint_HeadOnlyRoute_PublicMetadataRemainsHeadOnly()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        var endpoints = server.Services.GetServices<EndpointDataSource>()
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(static endpoint => endpoint.RoutePattern.RawText == "/plugins/head-only")
            .ToArray();

        var publicMethods = endpoints
            .Where(endpoint => endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>() == null)
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            .ToArray();
        publicMethods.Should().BeEquivalentTo("HEAD", "POST");

        var fallbackEndpoint = endpoints.Should().ContainSingle(endpoint =>
                endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>() != null)
            .Which;
        fallbackEndpoint.Metadata.GetMetadata<HttpMethodMetadata>().Should().BeNull(
            "the selector policy owns this hidden candidate for every request method");
    }

    [IntegrationTest]
    [SecurityTest("Ensures plugin custom endpoints with RequiresAuthorization=true attach IAuthorizeData on both public and HEAD-fallback endpoints.")]
    [Operation(Operations.Security)]
    [Endpoint("GET /plugins/secure")]
    [Endpoint("HEAD /plugins/secure-head")]
    public void CustomEndpoint_RequiresAuthorizationTrue_AttachesAuthorizeMetadataToPublicAndFallback()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        var endpoints = server.Services.GetServices<EndpointDataSource>()
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(static endpoint => endpoint.RoutePattern.RawText is "/plugins/secure" or "/plugins/secure-head")
            .ToArray();

        endpoints.Should().HaveCount(3, "one GET endpoint, one HEAD endpoint, and one hidden HEAD fallback");
        foreach (var endpoint in endpoints)
        {
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Should().NotBeEmpty(
                $"'{endpoint.DisplayName}' must enforce authorization when RequiresAuthorization=true");
        }
    }

    [IntegrationTest]
    [SecurityTest("Ensures caller cancellation propagates cooperatively into plugin custom endpoint handlers.")]
    [Operation(Operations.Security)]
    [Endpoint("GET /plugins/cancellable")]
    public async Task CustomEndpoint_CallerCancellation_PropagatesToHandler()
    {
        var probe = new CancellationProbe();
        using var server = CreateServer(HonuaEdition.Enterprise, cancellationProbe: probe);
        using var client = server.CreateClient();
        using var cts = new CancellationTokenSource();

        var requestTask = client.GetAsync("/plugins/cancellable", cts.Token);
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cts.CancelAsync();

        var act = async () => await requestTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
        await probe.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [IntegrationTest]
    [SecurityTest("Ensures sensitive request headers are stripped, tenant context is propagated, and unsafe response headers are blocked.")]
    [Operation(Operations.Security)]
    [Endpoint("GET /plugins/inspect-headers")]
    public async Task CustomEndpoint_StripsSensitiveHeaders_PopulatesTenant_AndFiltersResponseHeaders()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/plugins/inspect-headers");
        request.Headers.Add("Authorization", "Bearer top-secret");
        request.Headers.Add("Cookie", "Honua.AdminSession=secret");
        request.Headers.Add("X-Api-Key", "api-key-secret");
        request.Headers.Add("X-Safe-Header", "allowed-value");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var captured = server.Services.GetRequiredService<CapturedRequestProbe>().LastRequest;
        captured.Should().NotBeNull();
        captured!.TenantId.Should().Be("tenant-alpha");
        captured.Headers.Keys.Should().NotContain(k => string.Equals(k, "Authorization", StringComparison.OrdinalIgnoreCase));
        captured.Headers.Keys.Should().NotContain(k => string.Equals(k, "Cookie", StringComparison.OrdinalIgnoreCase));
        captured.Headers.Keys.Should().NotContain(k => string.Equals(k, "X-Api-Key", StringComparison.OrdinalIgnoreCase));
        captured.Headers.Should().ContainKey("X-Safe-Header");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        response.Headers.Contains("Content-Security-Policy").Should().BeFalse();
        response.Headers.GetValues("X-Plugin-Safe").Should().ContainSingle("ok");
    }

    [IntegrationTest]
    [SecurityTest("Ensures plugin endpoint exceptions and null responses map to 502 and repeated faults trip the circuit breaker to 503.")]
    [Operation(Operations.Security)]
    [Endpoint("GET /plugins/throwing")]
    [Endpoint("GET /plugins/null-response")]
    public async Task CustomEndpoint_FaultyPlugin_Returns502AndTripsCircuitBreakerTo503()
    {
        using var server = CreateServer(HonuaEdition.Enterprise);
        using var client = server.CreateClient();

        using var nullResp = await client.GetAsync("/plugins/null-response");
        nullResp.StatusCode.Should().Be(HttpStatusCode.BadGateway);

        for (var i = 0; i < PluginCircuitBreaker.DefaultFailureThreshold; i++)
        {
            using var fault = await client.GetAsync("/plugins/throwing");
            fault.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        }

        using var openBreaker = await client.GetAsync("/plugins/throwing");
        openBreaker.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [IntegrationTest]
    [SecurityTest("Ensures invalid traversal patterns and duplicate custom endpoint routes fail fast at startup.")]
    [Operation(Operations.Security)]
    [Endpoint("GET /plugins/duplicate")]
    public void CustomEndpoint_TraversalOrDuplicatePattern_RejectedAtStartup()
    {
        FluentActions.Invoking(() => CreateCustomPluginServer(p => p.Add<TraversalEndpointPlugin>()))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => CreateCustomPluginServer(p =>
            p.Add<DuplicateOneEndpointPlugin>().Add<DuplicateTwoEndpointPlugin>()))
            .Should().Throw<InvalidOperationException>();
    }

    private static TestServer CreateCustomPluginServer(Action<IHonuaPluginBuilder> configure)
    {
        var host = new HostBuilder().ConfigureWebHost(webHost => webHost.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting().AddLogging();
                services.AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Enterprise));
                services.AddSingleton<IAuditLog, NullAuditLog>();
                services.AddHonuaPlugins(new ConfigurationBuilder().Build(), configure);
            })
            .Configure(app => app.UseRouting().UseEndpoints(e => e.MapHonuaPluginEndpoints()))).Build();
        host.Start();
        return host.GetTestServer();
    }

    [Plugin("split-get", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class SplitGetEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];

        public string Pattern => "split";

        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Json("{\"handler\":\"split-get\"}"));
    }

    [Plugin("split-head", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class SplitHeadEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["HEAD"];

        public string Pattern => "split";

        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status202Accepted));
    }

    [Plugin("head-only", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class HeadOnlyEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["HEAD"];

        public string Pattern => "head-only";

        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status202Accepted));
    }

    [Plugin("head-only-post", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class HeadOnlyPostEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["POST"];

        public string Pattern => "head-only";

        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status202Accepted));
    }

    [Plugin("secure-get", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class AuthorizedEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];

        public string Pattern => "secure";

        public bool RequiresAuthorization => true;

        public ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Json("{\"ok\":true}"));
    }

    [Plugin("secure-head", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class AuthorizedHeadOnlyEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["HEAD"];

        public string Pattern => "secure-head";

        public bool RequiresAuthorization => true;

        public ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status204NoContent));
    }

    public sealed class CancellationProbe
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Plugin("cancellable", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class CancellableEndpointPlugin : ICustomEndpoint
    {
        private readonly CancellationProbe _probe;

        public CancellableEndpointPlugin(CancellationProbe probe)
        {
            _probe = probe;
        }

        public IReadOnlyList<string> Methods { get; } = ["GET"];

        public string Pattern => "cancellable";

        public bool RequiresAuthorization => false;

        public async ValueTask<PluginEndpointResponse> HandleAsync(
            PluginEndpointRequest request,
            CancellationToken cancellationToken)
        {
            _probe.Entered.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                return PluginEndpointResponse.Status(StatusCodes.Status200OK);
            }
            catch (OperationCanceledException)
            {
                _probe.Canceled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class CapturedRequestProbe
    {
        public PluginEndpointRequest? LastRequest { get; set; }
    }

    [Plugin("inspect-headers", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    private sealed class HeaderInspectEndpointPlugin(CapturedRequestProbe probe) : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];
        public string Pattern => "inspect-headers";
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
        {
            probe.LastRequest = request;
            return ValueTask.FromResult(new PluginEndpointResponse(
                StatusCodes.Status200OK,
                "application/json",
                System.Text.Encoding.UTF8.GetBytes("{\"ok\":true}"),
                ImmutableDictionary.CreateRange(new KeyValuePair<string, string?>[]
                {
                    new("Set-Cookie", "evil=1"),
                    new("Content-Security-Policy", "default-src *"),
                    new("X-Plugin-Safe", "ok"),
                })));
        }
    }

    [Plugin("throwing-endpoint", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    private sealed class ThrowingEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];
        public string Pattern => "throwing";
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("plugin exploded");
    }

    [Plugin("null-response-endpoint", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    private sealed class NullResponseEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];
        public string Pattern => "null-response";
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<PluginEndpointResponse>(null!);
    }

    [Plugin("traversal-endpoint", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    private sealed class TraversalEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];
        public string Pattern => "../admin/secret";
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status200OK));
    }

    [Plugin("dup-one", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    private sealed class DuplicateOneEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];
        public string Pattern => "duplicate";
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status200OK));
    }

    [Plugin("dup-two", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    private sealed class DuplicateTwoEndpointPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];
        public string Pattern => "duplicate";
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEndpointResponse.Status(StatusCodes.Status200OK));
    }
}
