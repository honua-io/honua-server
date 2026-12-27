// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class RealtimeNotificationSessionLimiterTests
{
    [UnitTest]
    public async Task Stream_ExceedingPrincipalCap_Returns429BeforeSubscribing()
    {
        var limiter = CreateLimiter(perPrincipal: 1, perTenant: 4, perNode: 8);
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        using var held = limiter.TryAcquire(CreateContext(limiter, "alice"));
        Assert.Equal(RealtimeNotificationAdmissionLimit.None, held.RejectedBy);
        Assert.True(held.Admitted);

        var rejectedContext = CreateContext(limiter, "alice");
        await RealtimeNotificationEndpoints.StreamAsync(
            rejectedContext,
            provider,
            new RealtimeNotificationEndpoints.StreamRequest(RealtimeFamily.Jobs, ["job-1"], 0, (_, _) => Task.FromResult(true)));

        Assert.Equal(StatusCodes.Status429TooManyRequests, rejectedContext.Response.StatusCode);
        Assert.Equal("2", rejectedContext.Response.Headers.RetryAfter.ToString());
        Assert.Equal("no-store", rejectedContext.Response.Headers.CacheControl.ToString());
        provider.DidNotReceive().Subscribe(Arg.Any<RealtimeSubscriptionRequest>());

        using var bob = limiter.TryAcquire(CreateContext(limiter, "bob"));
        Assert.Equal(RealtimeNotificationAdmissionLimit.None, bob.RejectedBy);
        Assert.True(bob.Admitted);
    }

    [UnitTest]
    public void Limiter_MultiTenantCap_IsolatesTenantsAndReclaimsOnDispose()
    {
        var limiter = CreateLimiter(perPrincipal: 2, perTenant: 2, perNode: 8);

        using var first = limiter.TryAcquire(CreateMultiTenantContext(limiter, "alice", "tenant-a"));
        using var second = limiter.TryAcquire(CreateMultiTenantContext(limiter, "bob", "tenant-a"));
        Assert.True(first.Admitted);
        Assert.True(second.Admitted);

        using var thirdInTenantA = limiter.TryAcquire(CreateMultiTenantContext(limiter, "carol", "tenant-a"));
        Assert.False(thirdInTenantA.Admitted);
        Assert.Equal(RealtimeNotificationAdmissionLimit.Tenant, thirdInTenantA.RejectedBy);

        using var tenantB = limiter.TryAcquire(CreateMultiTenantContext(limiter, "dave", "tenant-b"));
        Assert.True(tenantB.Admitted);
        Assert.Equal(RealtimeNotificationAdmissionLimit.None, tenantB.RejectedBy);

        first.Dispose();
        first.Dispose();
        Assert.Equal(2, limiter.ActiveSessions);

        using var reclaimed = limiter.TryAcquire(CreateMultiTenantContext(limiter, "carol", "tenant-a"));
        Assert.True(reclaimed.Admitted);
        Assert.Equal(RealtimeNotificationAdmissionLimit.None, reclaimed.RejectedBy);
    }

    [UnitTest]
    public void Limiter_SingleTenantMode_DoesNotPoolDistinctPrincipalsUnderTenantCap()
    {
        var limiter = CreateLimiter(perPrincipal: 1, perTenant: 1, perNode: 3);

        using var alice = limiter.TryAcquire(CreateSingleTenantContext(limiter, "alice", "default"));
        using var bob = limiter.TryAcquire(CreateSingleTenantContext(limiter, "bob", "default"));

        Assert.True(alice.Admitted);
        Assert.True(bob.Admitted);
        Assert.Equal(RealtimeNotificationAdmissionLimit.None, alice.RejectedBy);
        Assert.Equal(RealtimeNotificationAdmissionLimit.None, bob.RejectedBy);
        Assert.Equal(2, limiter.ActiveSessions);
    }

    [UnitTest]
    public async Task Stream_ExceedingNodeCap_Returns503BeforeSubscribing()
    {
        var limiter = CreateLimiter(perPrincipal: 2, perTenant: 2, perNode: 2);
        var provider = Substitute.For<IRealtimeFanoutProvider>();

        using var lease1 = limiter.TryAcquire(CreateContext(limiter, "alice"));
        using var lease2 = limiter.TryAcquire(CreateContext(limiter, "bob"));
        Assert.True(lease1.Admitted);
        Assert.True(lease2.Admitted);

        var rejectedContext = CreateContext(limiter, "carol");
        await RealtimeNotificationEndpoints.StreamAsync(
            rejectedContext,
            provider,
            new RealtimeNotificationEndpoints.StreamRequest(RealtimeFamily.Catalog, ["prod"], 0, (_, _) => Task.FromResult(true)));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, rejectedContext.Response.StatusCode);
        Assert.Equal("2", rejectedContext.Response.Headers.RetryAfter.ToString());
        Assert.Equal("no-store", rejectedContext.Response.Headers.CacheControl.ToString());
        provider.DidNotReceive().Subscribe(Arg.Any<RealtimeSubscriptionRequest>());
    }

    [UnitTest]
    public void RealtimeOptionsValidator_RejectsInvalidNotificationSessionLimits()
    {
        var validator = new RealtimeOptionsValidator();

        var zeroPrincipal = validator.Validate(null, new RealtimeOptions { MaxNotificationSessionsPerPrincipal = 0 });
        Assert.True(zeroPrincipal.Failed);

        var principalOverTenant = validator.Validate(null, new RealtimeOptions
        {
            MaxNotificationSessionsPerPrincipal = 64,
            MaxNotificationSessionsPerTenant = 32,
            MaxNotificationSessionsPerNode = 128,
        });
        Assert.True(principalOverTenant.Failed);

        var tenantOverNode = validator.Validate(null, new RealtimeOptions
        {
            MaxNotificationSessionsPerPrincipal = 16,
            MaxNotificationSessionsPerTenant = 128,
            MaxNotificationSessionsPerNode = 64,
        });
        Assert.True(tenantOverNode.Failed);
    }

    private static RealtimeNotificationSessionLimiter CreateLimiter(int perPrincipal, int perTenant, int perNode)
        => new(Options.Create(new RealtimeOptions
        {
            MaxNotificationSessionsPerPrincipal = perPrincipal,
            MaxNotificationSessionsPerTenant = perTenant,
            MaxNotificationSessionsPerNode = perNode,
        }));

    private static DefaultHttpContext CreateContext(RealtimeNotificationSessionLimiter limiter, string userId)
        => BuildContext(
            new ServiceCollection()
                .AddSingleton(limiter)
                .AddSingleton(Options.Create(new TenantContextOptions { Enabled = false })),
            userId);

    private static DefaultHttpContext CreateMultiTenantContext(
        RealtimeNotificationSessionLimiter limiter,
        string userId,
        string tenantId)
        => BuildContext(
            AddTenantServices(limiter, tenantId, new TenantContextOptions { Enabled = true }),
            userId);

    private static DefaultHttpContext CreateSingleTenantContext(
        RealtimeNotificationSessionLimiter limiter,
        string userId,
        string tenantId)
        => BuildContext(
            AddTenantServices(limiter, tenantId, new TenantContextOptions { Enabled = false }),
            userId);

    private static IServiceCollection AddTenantServices(
        RealtimeNotificationSessionLimiter limiter,
        string tenantId,
        TenantContextOptions tenantOptions)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);
        return new ServiceCollection()
            .AddSingleton(limiter)
            .AddSingleton(Options.Create(tenantOptions))
            .AddSingleton(tenantContext);
    }

    private static DefaultHttpContext BuildContext(IServiceCollection services, string userId)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)],
                "Bearer")),
        };
        context.Response.Body = new MemoryStream();
        return context;
    }
}
