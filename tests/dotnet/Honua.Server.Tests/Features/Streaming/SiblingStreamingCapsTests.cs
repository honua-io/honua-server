// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Realtime;
using Honua.Server.Features.Admin;
using Honua.Server.Features.CloudDemo;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

[SecurityTest]
[Protocol(TestProtocols.Streaming)]
public sealed class SiblingStreamingCapsTests
{
    [UnitTest]
    public void RealtimeOptionsValidator_RejectsInvalidSessionLimits()
    {
        var validator = new RealtimeOptionsValidator();

        validator.Validate(null, new RealtimeOptions { MaxNotificationSessionsPerPrincipal = 0 }).Succeeded.Should().BeFalse();
        validator.Validate(null, new RealtimeOptions
        {
            MaxNotificationSessionsPerPrincipal = 10,
            MaxNotificationSessionsPerTenant = 5,
            MaxNotificationSessionsPerNode = 20,
        }).Succeeded.Should().BeFalse();
        validator.Validate(null, new RealtimeOptions
        {
            MaxNotificationSessionsPerPrincipal = 5,
            MaxNotificationSessionsPerTenant = 25,
            MaxNotificationSessionsPerNode = 20,
        }).Succeeded.Should().BeFalse();
        validator.Validate(null, new RealtimeOptions()).Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public void SessionLimiter_IsolatesAnonymousClientsByNormalizedIpAndCapsNode()
    {
        var limiter = CreateLimiter(perPrincipal: 1, perTenant: 2, perNode: 2);
        var ipv4 = CreateAnonymousContext(IPAddress.Parse("192.0.2.10"));
        var mapped = CreateAnonymousContext(IPAddress.Parse("::ffff:192.0.2.10"));
        var other = CreateAnonymousContext(IPAddress.Parse("198.51.100.7"));
        var third = CreateAnonymousContext(IPAddress.Parse("203.0.113.9"));

        using var lease1 = limiter.TryAcquire(ipv4);
        lease1.Admitted.Should().BeTrue();

        using var duplicate = limiter.TryAcquire(mapped);
        duplicate.Admitted.Should().BeFalse();
        duplicate.RejectedBy.Should().Be(RealtimeNotificationAdmissionLimit.Principal);

        using var lease2 = limiter.TryAcquire(other);
        lease2.Admitted.Should().BeTrue();

        using var nodeOverflow = limiter.TryAcquire(third);
        nodeOverflow.Admitted.Should().BeFalse();
        nodeOverflow.RejectedBy.Should().Be(RealtimeNotificationAdmissionLimit.Node);

        lease1.Dispose();
        lease1.Dispose();
        limiter.ActiveSessions.Should().Be(1);

        using var admittedAfterRelease = limiter.TryAcquire(mapped);
        admittedAfterRelease.Admitted.Should().BeTrue();
    }

    [UnitTest]
    public async Task CloudDemoIncidentSse_ExceedingAnonymousIpCap_Returns429WithRetryAfter()
    {
        await using var app = await StartCloudDemoAppAsync(perPrincipal: 1, perTenant: 2, perNode: 2);
        var server = app.GetTestServer();
        using var client = server.CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var first = await client.GetAsync("/api/v1/realtime/incidents/sse", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        using var second = await client.GetAsync("/api/v1/realtime/incidents/sse?once=true", cts.Token);
        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        second.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(2));
        second.Headers.CacheControl?.NoStore.Should().BeTrue();

        first.Dispose();
        await cts.CancelAsync();
    }

    [UnitTest]
    public async Task AdminLiveStream_ExceedingPrincipalCap_Returns429BeforeSubscribing()
    {
        var provider = CreateIdleProvider(RealtimeFamily.Admin);
        var services = new ServiceCollection();
        services.AddSingleton(provider);
        services.AddSingleton(CreateLimiter(perPrincipal: 1, perTenant: 2, perNode: 2));
        await using var serviceProvider = services.BuildServiceProvider();
        var stream = new AdminLiveStream(
            serviceProvider,
            new HostingEnvironment { EnvironmentName = Environments.Production },
            new Honua.Infrastructure.Monitoring.MigrationState());

        var firstContext = CreateAdminContext(serviceProvider, "admin-1");
        using var firstLease = RealtimeNotificationSessionLimiter.TryOpen(firstContext);
        firstLease.Should().NotBeNull();

        var secondContext = CreateAdminContext(serviceProvider, "admin-1");
        await stream.HandleAsync(secondContext);

        secondContext.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        secondContext.Response.Headers.RetryAfter.ToString().Should().Be("2");
        secondContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        provider.DidNotReceive().Subscribe(Arg.Any<RealtimeSubscriptionRequest>());
    }

    [UnitTest]
    public async Task AlertBroadcaster_ExceedingMaxSubscribers_ThrowsBeforeWindowProbeAndRecoversAfterDispose()
    {
        var provider = CreateIdleProvider(RealtimeFamily.Alerts);
        await using var broadcaster = new RealtimeAlertNotificationBroadcaster(
            provider,
            NullLogger<RealtimeAlertNotificationBroadcaster>.Instance,
            maxSubscribers: 1);

        var first = await broadcaster.SubscribeAsync((_, _, _) => Task.CompletedTask);
        broadcaster.IsAtCapacity.Should().BeTrue();
        provider.ClearReceivedCalls();

        Func<Task> overflow = () => broadcaster.SubscribeAsync((_, _, _) => Task.CompletedTask).AsTask();
        await overflow.Should().ThrowAsync<RealtimeAlertSubscriberLimitExceededException>();
        await provider.DidNotReceive().GetWindowAsync(RealtimeFamily.Alerts, Arg.Any<CancellationToken>());

        await first.DisposeAsync();
        broadcaster.IsAtCapacity.Should().BeFalse();

        await using var replacement = await broadcaster.SubscribeAsync((_, _, _) => Task.CompletedTask);
        replacement.Should().NotBeNull();
    }

    [UnitTest]
    public async Task HandleAlertStream_WhenLimiterOrBroadcasterFull_RejectsBeforeWebSocketUpgrade()
    {
        var provider = CreateIdleProvider(RealtimeFamily.Alerts);
        await using var broadcaster = new RealtimeAlertNotificationBroadcaster(
            provider,
            NullLogger<RealtimeAlertNotificationBroadcaster>.Instance,
            maxSubscribers: 1);

        var services = new ServiceCollection();
        services.AddSingleton(CreateLimiter(perPrincipal: 1, perTenant: 2, perNode: 2));
        await using var serviceProvider = services.BuildServiceProvider();

        var (heldContext, _) = CreateWebSocketAdminContext(serviceProvider, "admin-ws");
        using var heldLease = RealtimeNotificationSessionLimiter.TryOpen(heldContext);
        heldLease.Should().NotBeNull();

        var (limitedContext, limitedWs) = CreateWebSocketAdminContext(serviceProvider, "admin-ws");
        await StreamingOperationsEndpoints.HandleAlertStream(broadcaster, limitedContext);
        limitedContext.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        limitedContext.Response.Headers.RetryAfter.ToString().Should().Be("2");
        limitedContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        await limitedWs.DidNotReceive().AcceptAsync(Arg.Any<WebSocketAcceptContext>());

        heldLease!.Dispose();
        await using var direct = await broadcaster.SubscribeAsync((_, _, _) => Task.CompletedTask);

        var (fullContext, fullWs) = CreateWebSocketAdminContext(serviceProvider, "admin-ws");
        await StreamingOperationsEndpoints.HandleAlertStream(broadcaster, fullContext);
        fullContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        fullContext.Response.Headers.RetryAfter.ToString().Should().Be("2");
        fullContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        await fullWs.DidNotReceive().AcceptAsync(Arg.Any<WebSocketAcceptContext>());
    }

    private static RealtimeNotificationSessionLimiter CreateLimiter(int perPrincipal, int perTenant, int perNode)
        => new(new RealtimeNotificationSessionLimits(perPrincipal, perTenant, perNode));

    private static DefaultHttpContext CreateAnonymousContext(IPAddress remoteIp)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        return context;
    }

    private static DefaultHttpContext CreateAdminContext(IServiceProvider services, string subject)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, subject),
            new Claim(AdminApiKeyPermission.PermissionClaimType, "admin:*"),
        ], "ApiKey"));
        return context;
    }

    private static (DefaultHttpContext Context, Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature WebSocketFeature)
        CreateWebSocketAdminContext(IServiceProvider services, string subject)
    {
        var context = CreateAdminContext(services, subject);
        var wsFeature = Substitute.For<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>();
        wsFeature.IsWebSocketRequest.Returns(true);
        context.Features.Set(wsFeature);
        return (context, wsFeature);
    }

    private static IRealtimeFanoutProvider CreateIdleProvider(RealtimeFamily family)
    {
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        provider.GetWindowAsync(family, Arg.Any<CancellationToken>())
            .Returns(new RealtimeLogWindow(family, 0, 0));
        provider.Subscribe(Arg.Any<RealtimeSubscriptionRequest>())
            .Returns(Substitute.For<IRealtimeSubscription>());
        return provider;
    }

    private static async Task<WebApplication> StartCloudDemoAppAsync(int perPrincipal, int perTenant, int perNode)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CloudDemoServices:Enabled"] = "true",
        });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireAuthenticatedUser());
        builder.Services.AddSingleton(CreateLimiter(perPrincipal, perTenant, perNode));
        var app = builder.Build();
        app.MapCloudDemoEndpoints();
        await app.StartAsync();
        return app;
    }
}
