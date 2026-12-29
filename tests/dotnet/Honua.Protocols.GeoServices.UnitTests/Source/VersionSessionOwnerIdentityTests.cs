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
        VersionSessionOwner.ResolveCallerOwner(context).Should().BeNull();
    }

    [UnitTest]
    public void TryResolve_StampedDevBypassAndBootstrapAdmin_PreserveAdminOwner()
    {
        foreach (var authType in new[] { "dev-bypass", "admin" })
        {
            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "admin"),
                    new Claim("auth_type", authType),
                    new Claim("api_key_id", "00000000-0000-0000-0000-000000000001")
                ],
                "ApiKey");
            CanonicalSecurityActor.StampAuthorityClaims(identity);
            var context = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };

            VersionSessionOwner.TryResolve(context).Should().Be(("admin", false));
            VersionSessionOwner.ResolveCallerOwner(context).Should().Be("admin");
        }
    }

    [UnitTest]
    public void TryResolve_PersistedApiKeyAndUnstampedAuthType_UseImmutableIdentifier()
    {
        var persistedIdentity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "shared-key"),
                new Claim("auth_type", "admin-api-key"),
                new Claim("api_key_id", "11111111-1111-1111-1111-111111111111")
            ],
            "ApiKey");
        CanonicalSecurityActor.StampAuthorityClaims(persistedIdentity);
        var persistedContext = new DefaultHttpContext { User = new ClaimsPrincipal(persistedIdentity) };
        VersionSessionOwner.TryResolve(persistedContext).Should().Be(("11111111-1111-1111-1111-111111111111", false));

        var forgedContext = ContextWith(
            new Claim(ClaimTypes.Name, "admin"),
            new Claim("auth_type", "dev-bypass"),
            new Claim(ClaimTypes.NameIdentifier, "sub-real"));
        VersionSessionOwner.TryResolve(forgedContext).Should().Be(("sub-real", false));
        VersionSessionOwner.ResolveCallerOwner(forgedContext).Should().Be("sub-real");
    }

    [UnitTest]
    public void ResolveCallerOwner_Unauthenticated_ReturnsNull()
    {
        var context = new DefaultHttpContext();

        VersionSessionOwner.TryResolve(context).Should().Be(("admin", false));
        VersionSessionOwner.ResolveCallerOwner(context).Should().BeNull();
    }

    private static DefaultHttpContext ContextWith(params Claim[] claims)
        => new() { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")) };
}
