// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Infrastructure.Authentication;

public sealed class IdentityOwnershipHardeningTests
{
    [UnitTest]
    public void TryResolvePrincipalBindingKey_OidcWithoutSubject_ReturnsNull()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "Shared Display Name")],
            "Bearer"));

        OwnerIdentityScope.TryResolvePrincipalBindingKey(principal).Should().BeNull();
    }

    [UnitTest]
    public void TryResolvePrincipalBindingKey_BootstrapApiKey_RemainsBound()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("auth_type", "admin"),
                new Claim(ClaimTypes.Name, "bootstrap-admin"),
            ],
            AuthenticationExtensions.ApiKeyScheme));

        OwnerIdentityScope.TryResolvePrincipalBindingKey(principal)
            .Should().Be("apikey:bootstrap:admin:bootstrap-admin:tenant:-");
    }

    [UnitTest]
    public void FeatureEditLockEnforcement_ResolvePrincipalName_PrefersSubjectOverDisplayName()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "Display Name"),
                new Claim(ClaimTypes.NameIdentifier, "sub-123"),
            ],
            "Bearer"));

        FeatureEditLockEnforcement.ResolvePrincipalName(principal).Should().Be("sub-123");
    }

    [UnitTest]
    public async Task ManagedMembershipRevalidation_CustomRoleClaimType_StripsProviderRolesOnReplaceAndDeactivation()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "user-1"),
                new Claim("iss", "https://idp.example"),
                new Claim("auth_type", "oidc"),
                new Claim("groups", "editors"),
            ],
            "Bearer",
            ClaimTypes.Name,
            ClaimTypes.Role));

        var activeSource = Substitute.For<IPrincipalMembershipSource>();
        activeSource.ResolveMembershipAsync("user-1", "https://idp.example", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(true, ["viewer"]));

        var active = await ManagedMembershipRevalidation.ApplyAsync(principal, (activeSource, "groups"));
        active.FindAll("groups").Should().BeEmpty();
        active.FindAll(ClaimTypes.Role).Select(static c => c.Value).Should().Equal("viewer");

        var inactiveSource = Substitute.For<IPrincipalMembershipSource>();
        inactiveSource.ResolveMembershipAsync("user-1", "https://idp.example", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(false, ["viewer"]));

        var inactive = await ManagedMembershipRevalidation.ApplyAsync(principal, (inactiveSource, "groups"));
        inactive.Identity!.IsAuthenticated.Should().BeFalse();
        inactive.FindAll("groups").Should().BeEmpty();
    }
}
