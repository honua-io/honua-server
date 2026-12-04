// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Infrastructure.RateLimiting;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

public sealed partial class RateLimitingMiddlewareTests
{
    [UnitTest]
    public async Task InvokeAsync_GeneralLimitingOff_StillEnforcesSignInThrottle()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions { PasswordSignInPerMinute = 2 });

        var statuses = await InvokeRepeatedlyAsync(middleware, 3, () =>
            WithEndpoint(CreateContext("198.51.100.170"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn)));

        statuses.Should().Equal(StatusCodes.Status200OK, StatusCodes.Status200OK, StatusCodes.Status429TooManyRequests);
    }

    [UnitTest]
    public async Task InvokeAsync_GeneralLimitingOff_StillEnforcesFixedEndpointCeiling()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions());

        var statuses = await InvokeRepeatedlyAsync(middleware, 2, () =>
            CreateContext("198.51.100.171", endpointName: "conformance-run", endpointLimit: 1));

        statuses.Should().Equal(StatusCodes.Status200OK, StatusCodes.Status429TooManyRequests);
    }

    [UnitTest]
    public async Task InvokeAsync_InvalidCredentialBranch_ThrottlesEveryRequestWithGeneralLimitingOff()
    {
        var middleware = CreateThrottlingMiddleware(
            new RateLimitThrottleOptions { InvalidCredentialPerMinute = 1 }, EndpointThrottle.InvalidCredential);

        var statuses = await InvokeRepeatedlyAsync(middleware, 2, () => CreateContext("198.51.100.172"));

        statuses.Should().Equal(StatusCodes.Status200OK, StatusCodes.Status429TooManyRequests);
    }

    [UnitTest]
    public async Task InvokeAsync_ThrottlesAndGeneralLimitingOff_PassesEveryRequest()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions { Enabled = false, PasswordSignInPerMinute = 1 });

        var statuses = await InvokeRepeatedlyAsync(middleware, 3, () =>
            WithEndpoint(CreateContext("198.51.100.173"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn)));

        statuses.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task InvokeAsync_GeneralLimitingOff_DoesNotMeterUnthrottledQueries()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions());

        var statuses = await InvokeRepeatedlyAsync(middleware, 5, () =>
        {
            var context = CreateContext("198.51.100.174");
            context.Request.Path = "/ogc/collections/parcels/items";
            return context;
        });

        statuses.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task InvokeAsync_DefaultThrottles_AdmitAnOfficeSigningInFromOneAddress()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions());

        var signIns = await InvokeRepeatedlyAsync(middleware, 20, () =>
            WithEndpoint(CreateContext("198.51.100.175"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn)));
        var singleSignOnStarts = await InvokeRepeatedlyAsync(middleware, 100, () =>
            WithEndpoint(CreateContext("198.51.100.175"), new RateLimitAttribute(EndpointThrottle.SingleSignOn)));

        signIns.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
        singleSignOnStarts.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task InvokeAsync_DefaultSignInThrottle_StillBoundsOneAddress()
    {
        var throttles = new RateLimitThrottleOptions();
        var middleware = CreateThrottlingMiddleware(throttles);

        var statuses = await InvokeRepeatedlyAsync(middleware, throttles.PasswordSignInPerMinute + 1, () =>
            WithEndpoint(CreateContext("198.51.100.176"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn)));
        var otherAddress = await InvokeRepeatedlyAsync(middleware, 1, () =>
            WithEndpoint(CreateContext("198.51.100.177"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn)));

        statuses[^1].Should().Be(StatusCodes.Status429TooManyRequests);
        otherAddress.Should().Equal(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task InvokeAsync_ThrottleRejection_NamesTheThrottleAndItsSettingWithRetryAfter()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions { PasswordSignInPerMinute = 1 });
        await middleware.InvokeAsync(
            WithEndpoint(CreateContext("198.51.100.178"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn)));

        var refused = WithEndpoint(CreateContext("198.51.100.178"), new RateLimitAttribute(EndpointThrottle.PasswordSignIn));
        await middleware.InvokeAsync(refused);

        refused.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        refused.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        refused.Response.Body.Position = 0;
        using var problem = await JsonDocument.ParseAsync(refused.Response.Body);
        problem.RootElement.GetProperty("detail").GetString().Should()
            .Contain("password sign in throttle").And.Contain("RateLimiting:Throttles:PasswordSignInPerMinute");
    }

    [UnitTest]
    public async Task InvokeAsync_SignInThrottle_CountsEveryIdentityAtOneAddressTogether()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions { PasswordSignInPerMinute = 2 });

        var statuses = new List<int>();
        foreach (var subject in new[] { "alice", "bob", "carol" })
        {
            var context = WithEndpoint(
                CreateContext("198.51.100.181", subject: subject), new RateLimitAttribute(EndpointThrottle.PasswordSignIn));
            await middleware.InvokeAsync(context);
            statuses.Add(context.Response.StatusCode);
        }

        statuses.Should().Equal(StatusCodes.Status200OK, StatusCodes.Status200OK, StatusCodes.Status429TooManyRequests);
    }

    [UnitTest]
    public async Task InvokeAsync_BearerIssuanceThrottle_CountsEachSignedInUserSeparately()
    {
        var middleware = CreateThrottlingMiddleware(new RateLimitThrottleOptions { BearerIssuancePerMinute = 1 });

        var statuses = new List<int>();
        foreach (var subject in new[] { "alice", "bob" })
        {
            var context = WithEndpoint(
                CreateContext("198.51.100.182", subject: subject), new RateLimitAttribute(EndpointThrottle.BearerIssuance));
            await middleware.InvokeAsync(context);
            statuses.Add(context.Response.StatusCode);
        }

        statuses.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task InvokeAsync_InvalidCredentialBranch_DoesNotSpendTheGeneralBudget()
    {
        var middleware = CreateIsolatedLimiter(
            new RateLimitingOptions { Enabled = true, GlobalRequestsPerMinute = 1 },
            new RateLimitThrottleOptions { InvalidCredentialPerMinute = 10 },
            EndpointThrottle.InvalidCredential);

        var statuses = await InvokeRepeatedlyAsync(middleware, 3, () => CreateContext("198.51.100.183"));

        statuses.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    [UnitTest]
    public void AddRateLimiting_RemovedSettings_StartAndHaveNoEffect()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:Enabled"] = "true",
                ["RateLimiting:QueryRequestsPerMinute"] = "5",
                ["RateLimiting:StatusCode"] = "503",
            })
            .Build();
        using var provider = new ServiceCollection().AddRateLimiting(configuration).BuildServiceProvider();

        provider.GetRequiredService<IOptions<RateLimitingOptions>>().Value
            .Should().BeEquivalentTo(new RateLimitingOptions());
        provider.GetRequiredService<IOptions<RateLimitThrottleOptions>>().Value
            .Should().BeEquivalentTo(new RateLimitThrottleOptions());
    }

    [UnitTest]
    public void AddRateLimiting_GroupedSettings_BindBothGroupsIndependently()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:General:Enabled"] = "false",
                ["RateLimiting:Throttles:PasswordSignInPerMinute"] = "7",
            })
            .Build();
        using var provider = new ServiceCollection().AddRateLimiting(configuration).BuildServiceProvider();

        provider.GetRequiredService<IOptions<RateLimitingOptions>>().Value.Enabled.Should().BeFalse();
        var throttles = provider.GetRequiredService<IOptions<RateLimitThrottleOptions>>().Value;
        throttles.Enabled.Should().BeTrue();
        throttles.PasswordSignInPerMinute.Should().Be(7);
    }

    private static RateLimitingMiddleware CreateThrottlingMiddleware(
        RateLimitThrottleOptions throttles, EndpointThrottle? requestThrottle = null)
        => CreateIsolatedLimiter(new RateLimitingOptions { Enabled = false }, throttles, requestThrottle);

    private static RateLimitingMiddleware CreateIsolatedLimiter(
        RateLimitingOptions general, RateLimitThrottleOptions throttles, EndpointThrottle? requestThrottle = null)
        => new(
            next: context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            new RateLimitingDependencies
            {
                PolicyStore = Substitute.For<IRateLimitPolicyStore>(),
                Options = Options.Create(general),
                Throttles = Options.Create(throttles),
                RequestThrottle = requestThrottle,
                Logger = NullLogger<RateLimitingMiddleware>.Instance,
                CounterStore = new ShardedRateLimitCounterStore(1024),
            });

    private static DefaultHttpContext WithEndpoint(DefaultHttpContext context, RateLimitAttribute rateLimit)
    {
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(rateLimit), "throttled-endpoint"));
        return context;
    }

    private static async Task<List<int>> InvokeRepeatedlyAsync(
        RateLimitingMiddleware middleware, int count, Func<DefaultHttpContext> createContext)
    {
        var statuses = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var context = createContext();
            await middleware.InvokeAsync(context);
            statuses.Add(context.Response.StatusCode);
        }

        return statuses;
    }
}
