// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Authentication;

public sealed class RbacRoleClaimsTests
{
    [UnitTheory]
    [InlineData(RbacOptions.DefaultRoleClaimType)]
    [InlineData("ROLES")]
    [InlineData(ClaimTypes.Role)]
    [InlineData(" ")]
    public void EnumerateAndIsAdmin_BuiltInClaimType_SkipEntitlementLookup(string claimType)
    {
        var options = new RbacOptions { RoleClaimType = claimType };
        var services = Substitute.For<IServiceProvider>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, "viewer"),
            new Claim("roles", "admin"),
            new Claim("groups", "editor"),
        ]));

        RbacRoleClaims.Enumerate(principal, options, services).Should().Equal("viewer", "admin");
        RbacRoleClaims.IsAdmin(principal, options, services).Should().BeTrue();

        services.DidNotReceive().GetService(typeof(ILicenseEntitlementService));
    }

    [UnitTest]
    public void EnumerateAndIsAdmin_CustomClaimType_CheckLiveEntitlementOnEveryDecision()
    {
        var options = new RbacOptions { RoleClaimType = "role" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, "viewer"),
            new Claim("role", "admin"),
        ]));
        var license = Substitute.For<ILicenseEntitlementService>();
        using var services = new ServiceCollection().AddSingleton(license).BuildServiceProvider();

        license.GetSnapshot().Returns(LicenseTestSupport.CreateSnapshot(HonuaEdition.Community));
        RbacRoleClaims.Enumerate(principal, options, services).Should().Equal("viewer");
        RbacRoleClaims.IsAdmin(principal, options, services).Should().BeFalse();

        license.GetSnapshot().Returns(LicenseTestSupport.CreateSnapshot(HonuaEdition.Enterprise));
        RbacRoleClaims.Enumerate(principal, options, services).Should().Equal("viewer", "admin");
        RbacRoleClaims.IsAdmin(principal, options, services).Should().BeTrue();

        license.GetSnapshot().Returns(LicenseTestSupport.CreateSnapshot(
            HonuaEdition.Community, LicenseValidationState.Expired, entitlements: []));
        RbacRoleClaims.Enumerate(principal, options, services).Should().Equal("viewer");
        RbacRoleClaims.IsAdmin(principal, options, services).Should().BeFalse();
    }
}
