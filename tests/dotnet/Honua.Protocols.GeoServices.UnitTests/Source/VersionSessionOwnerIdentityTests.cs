// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

[Protocol(TestProtocols.FeatureServer)]
public sealed class VersionSessionOwnerIdentityTests
{
    [UnitTest]
    public void TryResolve_SameDisplayNameDifferentSubjects_ReturnsDistinctOwners()
    {
        var first = ContextWith(new Claim(ClaimTypes.Name, "Alex"), new Claim(ClaimTypes.NameIdentifier, "sub-1"));
        var second = ContextWith(new Claim(ClaimTypes.Name, "Alex"), new Claim(ClaimTypes.NameIdentifier, "sub-2"));

        var (firstOwner, firstForbidden) = VersionSessionOwner.TryResolve(first);
        var (secondOwner, secondForbidden) = VersionSessionOwner.TryResolve(second);

        firstForbidden.Should().BeFalse();
        secondForbidden.Should().BeFalse();
        firstOwner.Should().Be("sub-1");
        secondOwner.Should().Be("sub-2");
    }

    [UnitTest]
    public void TryResolve_StampedQualifiedOwner_TakesPrecedence()
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "Alex"), new Claim(ClaimTypes.NameIdentifier, "sub-1")],
            "Bearer");
        CanonicalSecurityActor.StampFrameworkClaim(identity, OwnerIdentityScope.OwnerClaim, "idp-abc123|sub-1");
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };

        VersionSessionOwner.TryResolve(context).Should().Be(("idp-abc123|sub-1", false));
    }

    [UnitTest]
    public void TryResolve_AuthenticatedWithoutSubjectOrName_RequiresForbidden()
    {
        var context = ContextWith();

        VersionSessionOwner.TryResolve(context).Should().Be((null, true));
    }

    private static DefaultHttpContext ContextWith(params Claim[] claims)
        => new() { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")) };
}
