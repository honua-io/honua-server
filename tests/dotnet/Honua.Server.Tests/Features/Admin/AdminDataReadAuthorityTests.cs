// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[SecurityTest]
public sealed class AdminDataReadAuthorityTests
{
    [UnitTheory]
    [InlineData("admin")]
    [InlineData("*")]
    [InlineData("admin:*")]
    [InlineData("admin:write")]
    [InlineData("admin:manage")]
    public void CoversEveryLayer_FullAdministratorGrant_CoversEveryLayer(string permission)
        => Covers(new Claim(AdminApiKeyPermission.PermissionClaimType, permission)).Should().BeTrue();

    [UnitTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [InlineData("ops:read")]
    [InlineData("read:*")]
    public void CoversEveryLayer_NarrowerGrant_LeavesLayersToTheReadGrants(string permission)
        => Covers(new Claim(AdminApiKeyPermission.PermissionClaimType, permission)).Should().BeFalse();

    [UnitTest]
    public void CoversEveryLayer_AdministratorSession_CoversEveryLayer()
        => Covers(new Claim(ClaimTypes.Role, "admin")).Should().BeTrue();

    [UnitTest]
    public void CoversEveryLayer_AdministratorSessionWithNarrowerPermission_FollowsThePermission()
        => Covers(new Claim(ClaimTypes.Role, "admin"), new Claim(AdminApiKeyPermission.PermissionClaimType, "admin:read"))
            .Should().BeFalse();

    private static bool Covers(params Claim[] claims)
    {
        var identity = new ClaimsIdentity(claims, OidcAuthenticationExtensions.AdminSessionScheme);
        return AdminDataReadAuthority.CoversEveryLayer(new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = new ServiceCollection().AddOptions().BuildServiceProvider(),
        });
    }
}
