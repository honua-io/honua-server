// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Server.Features.HealthCheck;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.HealthCheck;

[Protocol(TestProtocols.Health)]
public sealed class ReverseProxyDeepHealthTests
{
    [UnitTest]
    public async Task ReverseProxyUrlHealthCheck_HealthyWhenNoMismatchAndDegradedWithHintWhenDetected()
    {
        var config = CreateDisabledForwardedHeadersConfig();
        var tracker = new ReverseProxyDiagnosticsTracker(config, NullLogger<ReverseProxyDiagnosticsTracker>.Instance);
        var check = new ReverseProxyUrlHealthCheck(tracker);

        var initial = await check.CheckHealthAsync(new HealthCheckContext());
        initial.Status.Should().Be(HealthStatus.Healthy);
        initial.Data["mismatch_detected"].Should().Be(false);

        await ObserveMismatchedHttpsRequestAsync(tracker, config);

        var degraded = await check.CheckHealthAsync(new HealthCheckContext());
        degraded.Status.Should().Be(HealthStatus.Degraded);
        degraded.Description.Should().Contain("Remediation:");
        degraded.Data["mismatch_detected"].Should().Be(true);
        degraded.Data["remediation_hint"].Should().BeOfType<string>()
            .Which.Should().Contain("ForwardedHeaders__Enabled=true")
            .And.Contain("PUBLIC_BASE_URL");
    }

    [UnitTest]
    public async Task DeepHealthDiagnosticsWriter_AdminAcceptJson_ReturnsSanitizedReverseProxyDiagnostics()
    {
        var config = CreateDisabledForwardedHeadersConfig();
        var tracker = new ReverseProxyDiagnosticsTracker(config, NullLogger<ReverseProxyDiagnosticsTracker>.Instance);
        await ObserveMismatchedHttpsRequestAsync(tracker, config);

        await using var provider = BuildAdminDiagnosticsProvider(tracker);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = responseBody;

        var handled = await DeepHealthDiagnosticsWriter.TryWriteAdminDiagnosticsAsync(context, ReadinessResult.Ready());

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().StartWith("application/json");
        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");

        responseBody.Position = 0;
        using var document = await JsonDocument.ParseAsync(responseBody);
        var root = document.RootElement;
        root.GetProperty("status").GetString().Should().Be("ready");
        root.GetProperty("checks_status").GetString().Should().Be("Degraded");
        var proxyCheck = root.GetProperty("checks").GetProperty(ReverseProxyUrlHealthCheck.CheckName);
        proxyCheck.GetProperty("status").GetString().Should().Be("Degraded");
        proxyCheck.GetProperty("data").GetProperty("mismatch_detected").GetBoolean().Should().BeTrue();
        proxyCheck.GetProperty("data").GetProperty("remediation_hint").GetString()
            .Should().Contain("ForwardedHeaders__Enabled=true");
    }

    [UnitTest]
    public async Task DeepHealthDiagnosticsWriter_NonAdminCaller_NeverReceivesDiagnostics()
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object?>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Failed());

        await using var services = new ServiceCollection().AddSingleton(authz).BuildServiceProvider();

        var acceptContext = new DefaultHttpContext { RequestServices = services };
        acceptContext.Request.Headers.Accept = "application/json";
        var handledAccept = await DeepHealthDiagnosticsWriter.TryWriteAdminDiagnosticsAsync(
            acceptContext,
            ReadinessResult.Ready());
        handledAccept.Should().BeFalse();

        var queryContext = new DefaultHttpContext { RequestServices = services };
        queryContext.Request.QueryString = new QueryString("?format=json");
        var handledQuery = await DeepHealthDiagnosticsWriter.TryWriteAdminDiagnosticsAsync(
            queryContext,
            ReadinessResult.Ready());
        handledQuery.Should().BeTrue();
        queryContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [UnitTest]
    public void AddProductionHealthChecks_RegistersReverseProxyUrlCheck()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddProductionHealthChecks(configuration);

        using var provider = services.BuildServiceProvider();
        var names = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations
            .Select(static registration => registration.Name)
            .ToArray();

        names.Should().Contain(ReverseProxyUrlHealthCheck.CheckName);
    }

    private static IConfiguration CreateDisabledForwardedHeadersConfig()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ForwardedHeaders:Enabled"] = "false" })
            .Build();

    private static async Task ObserveMismatchedHttpsRequestAsync(
        ReverseProxyDiagnosticsTracker tracker,
        IConfiguration config)
    {
        await using var probeServices = new ServiceCollection().AddSingleton(config).BuildServiceProvider();
        var observedContext = new DefaultHttpContext { RequestServices = probeServices };
        observedContext.Request.Scheme = "http";
        observedContext.Connection.LocalIpAddress = IPAddress.Parse("172.17.0.4");
        observedContext.Connection.LocalPort = 8080;
        observedContext.Request.Headers["X-Forwarded-Proto"] = "https";
        observedContext.Request.Headers["X-Forwarded-Host"] = "gis.customer.example";
        tracker.ObserveRequest(observedContext);
    }

    private static ServiceProvider BuildAdminDiagnosticsProvider(ReverseProxyDiagnosticsTracker tracker)
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object?>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Success());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(tracker);
        services.AddSingleton(authz);
        services.AddHealthChecks().AddCheck<ReverseProxyUrlHealthCheck>(
            ReverseProxyUrlHealthCheck.CheckName,
            HealthStatus.Degraded);
        return services.BuildServiceProvider();
    }
}
