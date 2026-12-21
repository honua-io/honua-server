// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Hosting.UnitTests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class WorkCallerMiddlewareTests
{
    [UnitTest]
    public async Task InvokeAsync_SignedInAndAnonymousCallersBehindOneAddress_AreChargedSeparately()
    {
        var signedIn = await CallerSeenDownstreamAsync(SignedIn("reader"), "203.0.113.9");
        var otherSignedIn = await CallerSeenDownstreamAsync(SignedIn("editor"), "203.0.113.9");
        var anonymous = await CallerSeenDownstreamAsync(new ClaimsPrincipal(new ClaimsIdentity()), "203.0.113.9");

        signedIn!.IsSignedIn.Should().BeTrue();
        otherSignedIn.Should().NotBe(signedIn);
        anonymous.Should().Be(new WorkCaller("203.0.113.9", IsSignedIn: false));
    }

    [UnitTest]
    public async Task InvokeAsync_AnonymousIPv6Neighbours_ShareOneCaller()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());

        var first = await CallerSeenDownstreamAsync(anonymous, "2001:db8:1:2::1");
        var second = await CallerSeenDownstreamAsync(anonymous, "2001:db8:1:2:ffff::9");

        second.Should().Be(first);
    }

    private static async Task<WorkCaller?> CallerSeenDownstreamAsync(ClaimsPrincipal user, string address)
    {
        WorkCaller? seen = null;
        var context = new DefaultHttpContext { User = user };
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        var middleware = new WorkCallerMiddleware(_ =>
        {
            seen = WorkCaller.Current;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        WorkCaller.Current.Should().BeNull();
        return seen;
    }

    private static ClaimsPrincipal SignedIn(string apiKeyId)
        => new(new ClaimsIdentity([new Claim("api_key_id", apiKeyId)], "ApiKey"));
}
